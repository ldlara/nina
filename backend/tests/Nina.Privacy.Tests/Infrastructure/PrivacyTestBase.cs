using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Nina.Privacy.Worker;
using Npgsql;

namespace Nina.Privacy.Tests.Infrastructure;

/// <summary>Um cuidador que entrou no bebê pelo fluxo real de convite/aceite.</summary>
public sealed record Member(Session Session, Guid MembershipId);

/// <summary>Cenários de privacidade: contas reais pela API, bebês/cuidadores pelo fluxo real, tempo avançado no BANCO (autoridade do relógio) e worker chamado direto.</summary>
public abstract class PrivacyTestBase(PostgresFixture postgres) : IntegrationTestBase(postgres)
{
    protected static string TodayUtc(int daysAgo = 0) => DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-daysAgo)).ToString("yyyy-MM-dd");

    protected PrivacyJobs Jobs => Factory.Services.GetRequiredService<PrivacyJobs>();

    protected Task RunWorkerAsync() => Jobs.RunOnceAsync(CancellationToken.None);

    protected Task<Session> NewUserAsync(string name = "Teste") => Api.RegisterAndVerifyAsync(name: name);

    protected Task GrantGuardianConsentAsync(Guid userId) =>
        AdminExecAsync(
            $"""
            INSERT INTO nina.consent_record (user_id, subject_baby_id, purpose_key, policy_version, text_hash, locale, status, source)
            VALUES ('{userId}', NULL, 'child_data_guardian', '1.0.0', '{new string('a', 64)}', 'pt-BR', 'GRANTED', 'ONBOARDING')
            """);

    protected async Task<Session> NewOwnerAsync(string name = "Dona")
    {
        var owner = await NewUserAsync(name);
        await GrantGuardianConsentAsync(owner.UserId);
        return owner;
    }

    protected async Task<Guid> CreateBabyAsync(Session owner, string name = "Nina")
    {
        var created = await Api.PostAsync(
            "/v1/babies", new JsonObject { ["display_name"] = name, ["birth_date"] = TodayUtc(90), ["timezone"] = "UTC" }, owner.AccessToken);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        return Guid.Parse(created.Json!["id"]!.GetValue<string>());
    }

    protected async Task<Member> JoinAsync(Session owner, Guid babyId, string role = "CAREGIVER", string name = "Cuidador")
    {
        var user = await NewUserAsync(name);
        var invited = await Api.PostAsync($"/v1/babies/{babyId}/invitations", new JsonObject { ["email"] = user.Email, ["role"] = role }, owner.AccessToken);
        Assert.Equal(HttpStatusCode.Created, invited.Status);
        var token = Factory.FamilyMailer.Sent.Last(m => m.To == user.Email).Token;
        var accepted = await Api.PostAsync("/v1/invitations/accept", new JsonObject { ["token"] = token }, user.AccessToken);
        Assert.Equal(HttpStatusCode.OK, accepted.Status);
        return new Member(user, Guid.Parse(invited.Json!["id"]!.GetValue<string>()));
    }

    /// <summary>Evento de sono gravado como o app o faria (INSERT por nina_app não está disponível aqui: o dono monta o cenário).</summary>
    protected Task AddSleepAsync(Guid babyId, Guid? createdBy, string note = "nota de teste") =>
        AdminExecAsync(
            $"""
            SELECT nina.guard_arm('migration');
            INSERT INTO nina.sleep_session (id, baby_id, start_at, end_at, tz, sleep_type, notes, source, created_by)
            VALUES (gen_random_uuid(), '{babyId}', now() - interval '3 hours', now() - interval '2 hours', 'UTC', 'NAP', '{note}', 'MANUAL', {(createdBy is null ? "NULL" : $"'{createdBy}'")})
            """);

    protected async Task<string> LoginAsync(Session s)
    {
        var response = await Api.PostAsync("/v1/auth/login", new JsonObject
        {
            ["email"] = s.Email,
            ["password"] = s.Password,
            ["device"] = new JsonObject { ["device_id"] = Guid.NewGuid().ToString(), ["platform"] = "IOS", ["device_label"] = "Outro aparelho", ["app_version"] = "1.0.0" },
        });
        Assert.True(response.Status == HttpStatusCode.OK, response.Json?.ToJsonString());
        return response.Json!["access_token"]!.GetValue<string>();
    }

    protected Task<ApiResponse> WithReauthAsync(HttpMethod method, string path, JsonNode? body, Session s, string scope, string? bearer = null) =>
        SendWithReauthAsync(method, path, body, s, scope, bearer);

    private async Task<ApiResponse> SendWithReauthAsync(HttpMethod method, string path, JsonNode? body, Session s, string scope, string? bearer)
    {
        var token = await Api.ReauthAsync(bearer is null ? s : s with { AccessToken = bearer }, scope);
        return await Api.SendAsync(method, path, body, bearer ?? s.AccessToken, ApiClient.Header("X-Reauth-Token", token));
    }

    /// <summary>Faz o tempo passar NO BANCO (autoridade do relógio): a janela de arrependimento do pedido de exclusão termina agora.</summary>
    protected Task ExpireDeletionWindowAsync(Guid userId) =>
        AdminExecAsync(
            $"""
            ALTER TABLE nina.account_deletion_request DISABLE TRIGGER account_deletion_request_guard;
            UPDATE nina.account_deletion_request SET requested_at = now() - interval '8 days', scheduled_for = now() - interval '1 minute'
             WHERE user_id = '{userId}' AND status = 'SCHEDULED';
            ALTER TABLE nina.account_deletion_request ENABLE TRIGGER account_deletion_request_guard
            """);

    protected Task ExpirePrivacyWindowAsync(Guid requestId) =>
        AdminExecAsync($"UPDATE nina.privacy_request SET scheduled_for = now() - interval '1 minute' WHERE id = '{requestId}'");

    /// <summary>Troca a política de exclusão (<c>privacy.owner_deletion_policy</c>) como o administrador de configuração faria (ator exigido pelo gatilho de auditoria).</summary>
    protected Task SetDeletionPolicyAsync(Guid actor, string policy) =>
        AdminExecAsync(
            $"""
            SELECT set_config('nina.user_id', '{actor}', false);
            UPDATE nina.app_parameter SET value = '"{policy}"'::jsonb WHERE param_key = 'privacy.owner_deletion_policy'
            """);

    protected async Task<long> AdminCountAsync(string sql, params NpgsqlParameter[] parameters) => await AdminScalarAsync<long>(sql, parameters);
}
