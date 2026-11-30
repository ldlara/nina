using System.Net;
using System.Text.Json.Nodes;
using Nina.Privacy.Tests.Infrastructure;

namespace Nina.Privacy.Tests.Integration;

/// <summary>Auditoria somente leitura: só o que o catálogo permite, sem dados de terceiros, e atividade de acesso do bebê só para o Owner.</summary>
public sealed class AuditTests(PostgresFixture postgres) : PrivacyTestBase(postgres)
{
    [Fact]
    public async Task My_events_are_mine_only_with_catalog_filtered_metadata_and_stable_opaque_paging()
    {
        var a = await NewOwnerAsync("A");
        var b = await NewOwnerAsync("B");
        await WithReauthAsync(HttpMethod.Post, "/v1/me/data-exports", new JsonObject(), a, "DATA_EXPORT_REQUEST");
        await AdminExecAsync($"SELECT set_config('nina.user_id', '{a.UserId}', false); SELECT nina.audit('auth.login', NULL, NULL, NULL, NULL, 'rq-secret', 'SUCCESS', decode(repeat('ab', 32), 'hex'), '{{\"method\": \"PASSWORD\"}}')");

        var all = await Api.GetAsync("/v1/me/audit-events?limit=100", a.AccessToken);
        var items = all.Json!["items"]!.AsArray();
        Assert.True(items.Count >= 3);
        var raw = all.Json.ToJsonString();
        foreach (var forbidden in new[] { "ip_hash", "request_id", "rq-secret", "jti", "actor_user_id", b.UserId.ToString() })
        {
            Assert.DoesNotContain(forbidden, raw, StringComparison.Ordinal);
        }

        Assert.Contains(items, i => i!["action"]!.GetValue<string>() == "data_export.requested");
        Assert.Contains(items, i => i!["action"]!.GetValue<string>() == "auth.reauth_consumed" && i["metadata_safe"]!["scope"] is not null && i["metadata_safe"]!["jti"] is null);
        Assert.Contains(items, i => i!["metadata_safe"]!["method"]?.GetValue<string>() == "PASSWORD");
        Assert.All(items, i => Assert.True(Guid.TryParse(i!["id"]!.GetValue<string>(), out _)));
        Assert.DoesNotContain((await Api.GetAsync("/v1/me/audit-events", b.AccessToken)).Json!["items"]!.AsArray(), i => i!["action"]!.GetValue<string>().StartsWith("data_export", StringComparison.Ordinal));

        var p1 = await Api.GetAsync("/v1/me/audit-events?limit=1", a.AccessToken);
        var token = p1.Json!["page"]!["next_page_token"]!.GetValue<string>();
        var p2 = await Api.GetAsync($"/v1/me/audit-events?limit=1&page_token={Uri.EscapeDataString(token)}", a.AccessToken);
        Assert.NotEqual(p1.Json["items"]![0]!["id"]!.ToString(), p2.Json!["items"]![0]!["id"]!.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.GetAsync($"/v1/me/audit-events?page_token={Uri.EscapeDataString(token)}x", a.AccessToken)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.GetAsync($"/v1/me/audit-events?page_token={Uri.EscapeDataString(token)}", b.AccessToken)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.GetAsync("/v1/me/audit-events")).Status);
    }

    [Fact]
    public async Task Baby_access_activity_is_for_the_owner_only_and_leaks_nothing_across_families()
    {
        var owner = await NewOwnerAsync("Dona");
        var baby = await CreateBabyAsync(owner);
        var caregiver = await JoinAsync(owner, baby, "CAREGIVER", "Vovó");
        var revoked = await JoinAsync(owner, baby, "READ_ONLY", "Ex");
        await Api.DeleteAsync($"/v1/babies/{baby}/caregivers/{revoked.MembershipId}", owner.AccessToken);
        var otherOwner = await NewOwnerAsync("Outra");
        var otherBaby = await CreateBabyAsync(otherOwner);
        await JoinAsync(otherOwner, otherBaby, "CAREGIVER", "Intrusa Alheia");

        var ok = await Api.GetAsync($"/v1/babies/{baby}/audit-events", owner.AccessToken);
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        var items = ok.Json!["items"]!.AsArray();
        var actions = items.Select(i => i!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("baby.invitation_accepted", actions);
        Assert.Contains("baby.member_removed", actions);
        var accepted = items.First(i => i!["action"]!.GetValue<string>() == "baby.invitation_accepted" && i["actor"]!["display_name"]!.GetValue<string>() == "Vovó")!;
        Assert.Equal(caregiver.Session.UserId.ToString(), accepted["actor"]!["id"]!.GetValue<string>());
        Assert.Equal("CAREGIVER", accepted["metadata_safe"]!["role"]!.GetValue<string>());
        var raw = ok.Json.ToJsonString();
        Assert.DoesNotContain("Intrusa", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("ip_hash", raw, StringComparison.Ordinal);
        Assert.DoesNotContain(".org", raw, StringComparison.Ordinal);   // nenhum e-mail

        Assert.Equal("FORBIDDEN_ROLE", (await Api.GetAsync($"/v1/babies/{baby}/audit-events", caregiver.Session.AccessToken)).Code);
        Assert.Equal("ACCESS_REVOKED", (await Api.GetAsync($"/v1/babies/{baby}/audit-events", revoked.Session.AccessToken)).Code);

        var stranger = await Api.GetAsync($"/v1/babies/{baby}/audit-events", otherOwner.AccessToken);
        var ghost = await Api.GetAsync($"/v1/babies/{Guid.NewGuid()}/audit-events", otherOwner.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, stranger.Status);
        Assert.Equal(ghost.Json!["type"]!.ToString(), stranger.Json!["type"]!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.GetAsync($"/v1/babies/{baby}/audit-events")).Status);

        var paged = await Api.GetAsync($"/v1/babies/{baby}/audit-events?limit=1", owner.AccessToken);
        var token = paged.Json!["page"]!["next_page_token"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.GetAsync($"/v1/babies/{otherBaby}/audit-events?page_token={Uri.EscapeDataString(token)}", otherOwner.AccessToken)).Status);   // token amarrado ao bebê
    }

    [Fact]
    public async Task Audit_chain_stays_valid_after_the_privacy_flows()
    {
        var owner = await NewOwnerAsync();
        await CreateBabyAsync(owner);
        await WithReauthAsync(HttpMethod.Post, "/v1/me/deletion-request", new JsonObject { ["confirm"] = true }, owner, "ACCOUNT_DELETE");
        await ExpireDeletionWindowAsync(owner.UserId);
        await RunWorkerAsync();
        Assert.True(await AdminScalarAsync<bool>("SELECT ok FROM nina.verify_audit_chain()"));
        Assert.Equal("42501", await AppSqlStateAsync("DELETE FROM nina.audit_event"));
    }

    private async Task<string?> AppSqlStateAsync(string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(Database.AppConnectionString);
        await connection.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, connection);
        try
        {
            await cmd.ExecuteNonQueryAsync();
            return null;
        }
        catch (Npgsql.PostgresException ex)
        {
            return ex.SqlState;
        }
    }
}
