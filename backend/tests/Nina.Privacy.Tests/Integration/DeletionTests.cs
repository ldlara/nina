using System.Net;
using System.Text.Json.Nodes;
using Nina.Privacy.Export;
using Nina.Privacy.Tests.Infrastructure;

namespace Nina.Privacy.Tests.Integration;

/// <summary>Exclusão de conta (RF-045, ADR-0008/0010): só Owner, cascata por padrão, 7 dias de arrependimento e execução pelo worker.</summary>
public sealed class DeletionTests(PostgresFixture postgres) : PrivacyTestBase(postgres)
{
    private static JsonObject Confirm(bool others = true) => new() { ["confirm"] = true, ["acknowledge_other_caregivers"] = others };

    private async Task<(Session Owner, Guid Baby, Member Caregiver)> SharedAsync()
    {
        var owner = await NewOwnerAsync("Dona");
        var baby = await CreateBabyAsync(owner);
        var caregiver = await JoinAsync(owner, baby);
        await AddSleepAsync(baby, owner.UserId);
        await AddSleepAsync(baby, caregiver.Session.UserId);
        return (owner, baby, caregiver);
    }

    private Task<ApiResponse> DeleteAccountAsync(Session s, JsonNode? body, string? bearer = null) =>
        WithReauthAsync(HttpMethod.Post, "/v1/me/deletion-request", body, s, "ACCOUNT_DELETE", bearer);

    [Fact]
    public async Task Only_an_active_owner_can_request_deletion_and_others_are_pointed_to_privacy_requests()
    {
        var (_, _, caregiver) = await SharedAsync();
        var denied = await DeleteAccountAsync(caregiver.Session, Confirm());
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Equal("FORBIDDEN_ROLE", denied.Code);
        Assert.Equal("/me/privacy-requests", denied.Json!["privacy_request_path"]!.GetValue<string>());
        var stranger = await NewUserAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAccountAsync(stranger, Confirm())).Status);
        Assert.Equal(0L, await AdminCountAsync("SELECT count(*) FROM nina.account_deletion_request"));
    }

    [Fact]
    public async Task Shared_babies_need_an_explicit_acknowledgement_under_the_default_cascade_policy()
    {
        var (owner, baby, _) = await SharedAsync();
        var undecided = await DeleteAccountAsync(owner, new JsonObject { ["confirm"] = true });
        Assert.Equal(HttpStatusCode.Conflict, undecided.Status);
        Assert.Equal("OWNER_DECISION_REQUIRED", undecided.Code);
        Assert.Equal("CASCADE", undecided.Json!["deletion_policy"]!.GetValue<string>());
        Assert.Equal(baby.ToString(), undecided.Json["babies_requiring_decision"]![0]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await DeleteAccountAsync(owner, new JsonObject { ["confirm"] = false })).Status);
        Assert.Equal(0L, await AdminCountAsync("SELECT count(*) FROM nina.account_deletion_request"));
    }

    [Fact]
    public async Task Request_needs_reauth_schedules_after_seven_days_ends_sessions_and_notifies_caregivers()
    {
        var (owner, _, _) = await SharedAsync();
        var noReauth = await Api.PostAsync("/v1/me/deletion-request", Confirm(), owner.AccessToken);
        Assert.Equal("REAUTH_REQUIRED", noReauth.Code);
        Assert.Equal(0L, await AdminCountAsync("SELECT count(*) FROM nina.account_deletion_request"));

        var ok = await DeleteAccountAsync(owner, Confirm());
        Assert.Equal(HttpStatusCode.Accepted, ok.Status);
        Assert.Equal("SCHEDULED", ok.Json!["status"]!.GetValue<string>());
        Assert.Equal("CASCADE", ok.Json["policy"]!.GetValue<string>());
        Assert.Equal(7, ok.Json["grace_days"]!.GetValue<int>());
        var span = DateTimeOffset.Parse(ok.Json["scheduled_for"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
                   - DateTimeOffset.Parse(ok.Json["requested_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(7, span.TotalDays, 0.001);
        Assert.Equal(1, ok.Json["caregivers_notification"]!["recipients_count"]!.GetValue<int>());
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.outbox_message WHERE event_type = 'SharedBabyDeletionScheduled'"));
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.outbox_message WHERE event_type = 'AccountDeletionRequested'"));
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.account_deletion_request WHERE confirmed_at IS NOT NULL"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.GetAsync("/v1/me/deletion-request", owner.AccessToken)).Status);   // sessões encerradas
        var again = await LoginAsync(owner);
        var got = await Api.GetAsync("/v1/me/deletion-request", again);
        Assert.Equal("SCHEDULED", got.Json!["status"]!.GetValue<string>());
        Assert.Equal("DELETION_REQUEST_OPEN", (await DeleteAccountAsync(owner, Confirm(), again)).Code);
    }

    [Fact]
    public async Task Cancellation_inside_the_window_stops_the_execution()
    {
        var (owner, baby, _) = await SharedAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await DeleteAccountAsync(owner, Confirm())).Status);
        var bearer = await LoginAsync(owner);
        await RunWorkerAsync();   // antes de scheduled_for nada acontece
        Assert.Equal("ACTIVE", await AdminScalarAsync<string>($"SELECT status FROM nina.app_user WHERE id = '{owner.UserId}'"));

        Assert.Equal(HttpStatusCode.NoContent, (await Api.DeleteAsync("/v1/me/deletion-request", bearer)).Status);
        Assert.Equal("CANCELLED", await AdminScalarAsync<string>($"SELECT status FROM nina.account_deletion_request WHERE user_id = '{owner.UserId}'"));
        Assert.Equal(HttpStatusCode.NotFound, (await Api.DeleteAsync("/v1/me/deletion-request", bearer)).Status);
        Assert.Equal("CANCELLED", (await Api.GetAsync("/v1/me/deletion-request", bearer)).Json!["status"]!.GetValue<string>());
        await RunWorkerAsync();
        Assert.Null(await AdminScalarAsync<DateTime?>($"SELECT deleted_at FROM nina.baby WHERE id = '{baby}'"));
        Assert.Equal(HttpStatusCode.Accepted, (await DeleteAccountAsync(owner, Confirm(), bearer)).Status);   // pode pedir de novo
    }

    [Fact]
    public async Task Full_flow_after_the_window_the_worker_cascades_anonymizes_and_records_everything()
    {
        var (owner, baby, caregiver) = await SharedAsync();
        var export = await Api.PostAsync("/v1/me/data-exports", new JsonObject(), owner.AccessToken);
        var exportId = Guid.Parse(export.Json!["id"]!.GetValue<string>());
        Assert.True(Factory.ExportStore.Exists(ExportKeys.For(exportId)));
        Assert.Equal(HttpStatusCode.Accepted, (await DeleteAccountAsync(owner, Confirm())).Status);

        await ExpireDeletionWindowAsync(owner.UserId);
        var late = await Api.DeleteAsync("/v1/me/deletion-request", await LoginAsync(owner));
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Equal("DELETION_NOT_CANCELLABLE", late.Code);

        await RunWorkerAsync();

        // conta anonimizada, sem PII, sessões revogadas/removidas
        Assert.Equal("DELETED", await AdminScalarAsync<string>($"SELECT status FROM nina.app_user WHERE id = '{owner.UserId}'"));
        Assert.Null(await AdminScalarAsync<string>($"SELECT email FROM nina.app_user WHERE id = '{owner.UserId}'"));
        Assert.Null(await AdminScalarAsync<string>($"SELECT display_name FROM nina.app_user WHERE id = '{owner.UserId}'"));
        Assert.Equal(0L, await AdminCountAsync($"SELECT count(*) FROM nina.auth_session WHERE user_id = '{owner.UserId}'"));
        Assert.Equal("COMPLETED", await AdminScalarAsync<string>($"SELECT status FROM nina.account_deletion_request WHERE user_id = '{owner.UserId}'"));
        // cascata: bebê (também para o cuidador) vira casca sem conteúdo, eventos e vínculos somem
        Assert.NotNull(await AdminScalarAsync<DateTime?>($"SELECT deleted_at FROM nina.baby WHERE id = '{baby}'"));
        Assert.Null(await AdminScalarAsync<string>($"SELECT display_name FROM nina.baby WHERE id = '{baby}'"));
        Assert.Equal(0L, await AdminCountAsync($"SELECT count(*) FROM nina.sleep_session WHERE baby_id = '{baby}'"));
        Assert.Equal(0L, await AdminCountAsync($"SELECT count(*) FROM nina.caregiver_membership WHERE baby_id = '{baby}' AND status = 'ACTIVE'"));
        Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync($"/v1/babies/{baby}", caregiver.Session.AccessToken)).Status);
        Assert.Equal("ACTIVE", await AdminScalarAsync<string>($"SELECT status FROM nina.app_user WHERE id = '{caregiver.Session.UserId}'"));   // o cuidador segue com a conta
        // ledger, auditoria, outbox, consentimentos e arquivo de exportação
        Assert.Equal(1L, await AdminCountAsync($"SELECT count(*) FROM nina.erasure_ledger WHERE entity_type = 'BABY' AND entity_id = '{baby}'"));
        Assert.Equal(1L, await AdminCountAsync($"SELECT count(*) FROM nina.erasure_ledger WHERE entity_type = 'USER' AND entity_id = '{owner.UserId}'"));
        foreach (var action in new[] { "account.erased", "baby.erased", "account.cascade_shared_baby_erased", "account.deletion_requested" })
        {
            Assert.True(await AdminCountAsync($"SELECT count(*) FROM nina.audit_event WHERE action = '{action}'") >= 1, action);
        }

        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.outbox_message WHERE event_type = 'SharedBabyDeletedNotice'"));
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.outbox_message WHERE event_type = 'AccountDeleted'"));
        Assert.True(await AdminCountAsync($"SELECT count(*) FROM nina.consent_record WHERE user_id = '{owner.UserId}' AND status = 'REVOKED' AND source = 'SYSTEM'") >= 1);
        Assert.False(Factory.ExportStore.Exists(ExportKeys.For(exportId)));
        Assert.True(await AdminScalarAsync<bool>("SELECT ok FROM nina.verify_audit_chain()"));
        await RunWorkerAsync();   // idempotente
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.audit_event WHERE action = 'account.erased'"));
    }

    [Fact]
    public async Task Block_policy_refuses_and_transfer_policy_hands_the_baby_to_the_oldest_caregiver()
    {
        var (owner, baby, caregiver) = await SharedAsync();
        await SetDeletionPolicyAsync(owner.UserId, "BLOCK");
        var blocked = await DeleteAccountAsync(owner, Confirm());
        Assert.Equal("OWNER_DECISION_REQUIRED", blocked.Code);
        Assert.Equal("BLOCK", blocked.Json!["deletion_policy"]!.GetValue<string>());

        await SetDeletionPolicyAsync(owner.UserId, "TRANSFER_OWNERSHIP");
        Assert.Equal(HttpStatusCode.Accepted, (await DeleteAccountAsync(owner, new JsonObject { ["confirm"] = true })).Status);
        await ExpireDeletionWindowAsync(owner.UserId);
        await RunWorkerAsync();
        Assert.Equal("DELETED", await AdminScalarAsync<string>($"SELECT status FROM nina.app_user WHERE id = '{owner.UserId}'"));
        Assert.Null(await AdminScalarAsync<DateTime?>($"SELECT deleted_at FROM nina.baby WHERE id = '{baby}'"));
        Assert.Equal(HttpStatusCode.OK, (await Api.GetAsync($"/v1/babies/{baby}", caregiver.Session.AccessToken)).Status);
        Assert.Equal("OWNER", (await Api.GetAsync($"/v1/babies/{baby}", caregiver.Session.AccessToken)).Json!["my_role"]!.GetValue<string>());
    }

    [Fact]
    public async Task Owner_without_other_caregivers_needs_no_acknowledgement_and_idempotency_replays()
    {
        var owner = await NewOwnerAsync();
        await CreateBabyAsync(owner);
        var key = Guid.NewGuid().ToString();
        var token = await Api.ReauthAsync(owner, "ACCOUNT_DELETE");
        var headers = ApiClient.Headers(("X-Reauth-Token", token), ("Idempotency-Key", key));
        var first = await Api.PostAsync("/v1/me/deletion-request", new JsonObject { ["confirm"] = true }, owner.AccessToken, headers);
        Assert.Equal(HttpStatusCode.Accepted, first.Status);
        Assert.Null(first.Json!["caregivers_notification"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null ? null : "x");
        var replay = await Api.PostAsync("/v1/me/deletion-request", new JsonObject { ["confirm"] = true }, owner.AccessToken, headers);
        Assert.Equal("true", replay.Header("Idempotent-Replayed"));
    }

    [Fact]
    public async Task Deletion_endpoints_require_authentication_and_expose_nothing_of_others()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.GetAsync("/v1/me/deletion-request")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.DeleteAsync("/v1/me/deletion-request")).Status);
        var (owner, _, caregiver) = await SharedAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await DeleteAccountAsync(owner, Confirm())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync("/v1/me/deletion-request", caregiver.Session.AccessToken)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Api.DeleteAsync("/v1/me/deletion-request", caregiver.Session.AccessToken)).Status);
        Assert.Equal("SCHEDULED", await AdminScalarAsync<string>($"SELECT status FROM nina.account_deletion_request WHERE user_id = '{owner.UserId}'"));
    }
}
