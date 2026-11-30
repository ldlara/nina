using System.Net;
using System.Text.Json.Nodes;
using Nina.Privacy.Tests.Infrastructure;

namespace Nina.Privacy.Tests.Integration;

/// <summary>Requisições de privacidade (ADR-0010 item 3): caminho do não-Owner, prazos, janela de 7 dias, cancelamento e anonimização sem tocar no bebê.</summary>
public sealed class PrivacyRequestTests(PostgresFixture postgres) : PrivacyTestBase(postgres)
{
    private const string Path = "/v1/me/privacy-requests";

    private Task<ApiResponse> CreateAsync(Session s, JsonObject body, string? bearer = null) =>
        WithReauthAsync(HttpMethod.Post, Path, body, s, "PRIVACY_REQUEST", bearer);

    private async Task<(Session Owner, Guid Baby, Member Caregiver)> ScenarioAsync()
    {
        var owner = await NewOwnerAsync("Dona");
        var baby = await CreateBabyAsync(owner);
        var caregiver = await JoinAsync(owner, baby);
        await AddSleepAsync(baby, owner.UserId);
        await AddSleepAsync(baby, caregiver.Session.UserId);
        return (owner, baby, caregiver);
    }

    [Fact]
    public async Task Caregiver_anonymization_is_scheduled_with_deadlines_and_needs_confirm_and_reauth()
    {
        var (_, _, c) = await ScenarioAsync();
        Assert.Equal("REQUIRED", (await CreateAsync(c.Session, new JsonObject { ["type"] = "ANONYMIZATION" })).FieldErrorCode("confirm"));
        Assert.Equal("UNSUPPORTED_VALUE", (await CreateAsync(c.Session, new JsonObject { ["type"] = "DELETE_ALL" })).FieldErrorCode("type"));
        var noReauth = await Api.PostAsync(Path, new JsonObject { ["type"] = "ANONYMIZATION", ["confirm"] = true }, c.Session.AccessToken);
        Assert.Equal("REAUTH_REQUIRED", noReauth.Code);

        var ok = await CreateAsync(c.Session, new JsonObject { ["type"] = "ANONYMIZATION", ["confirm"] = true });
        Assert.Equal(HttpStatusCode.Accepted, ok.Status);
        Assert.Equal("SCHEDULED", ok.Json!["status"]!.GetValue<string>());
        var requested = DateTimeOffset.Parse(ok.Json["requested_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(7, (DateTimeOffset.Parse(ok.Json["scheduled_for"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) - requested).TotalDays, 0.001);
        Assert.Equal(15, (DateTimeOffset.Parse(ok.Json["due_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) - requested).TotalDays, 0.001);
        Assert.NotNull(ok.Json["acknowledged_at"]);
        Assert.StartsWith("/v1/me/privacy-requests/", ok.Header("Location"), StringComparison.Ordinal);

        var dup = await CreateAsync(c.Session, new JsonObject { ["type"] = "ANONYMIZATION", ["confirm"] = true });
        Assert.Equal("PRIVACY_REQUEST_OPEN", dup.Code);
        Assert.Equal(1L, await AdminCountAsync($"SELECT count(*) FROM nina.privacy_request WHERE user_id = '{c.Session.UserId}'"));
    }

    [Fact]
    public async Task Owner_cannot_anonymize_but_can_use_access_and_correction()
    {
        var (owner, _, _) = await ScenarioAsync();
        var refused = await CreateAsync(owner, new JsonObject { ["type"] = "ANONYMIZATION", ["confirm"] = true });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("ACCOUNT_DELETION_REQUIRED", refused.Code);
        Assert.Equal(HttpStatusCode.Accepted, (await CreateAsync(owner, new JsonObject { ["type"] = "ACCESS" })).Status);
        var correction = await CreateAsync(owner, new JsonObject { ["type"] = "CORRECTION", ["note"] = "Meu nome está errado" });
        Assert.Equal("REQUESTED", correction.Json!["status"]!.GetValue<string>());
        Assert.DoesNotContain("note", correction.Json.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("Meu nome está errado", await AdminScalarAsync<string>($"SELECT note FROM nina.privacy_request WHERE id = '{correction.Json["id"]}'"));
        Assert.Equal("TOO_LONG", (await CreateAsync(owner, new JsonObject { ["type"] = "CORRECTION", ["note"] = new string('x', 1001) })).FieldErrorCode("note"));
    }

    [Fact]
    public async Task Access_and_export_generate_a_personal_only_export_and_complete_after_the_worker_runs()
    {
        var (_, _, c) = await ScenarioAsync();
        var access = await CreateAsync(c.Session, new JsonObject { ["type"] = "ACCESS" });
        var requestId = access.Json!["id"]!.GetValue<string>();
        var exportId = access.Json["data_export_id"]!.GetValue<string>();   // retornado já na criação
        Assert.NotNull(exportId);
        var done = await Api.GetAsync($"{Path}/{requestId}", c.Session.AccessToken);
        Assert.Equal("COMPLETED", done.Json!["status"]!.GetValue<string>());
        Assert.Equal(exportId, done.Json["data_export_id"]!.GetValue<string>());
        var export = await Api.GetAsync($"/v1/me/data-exports/{exportId}", c.Session.AccessToken);
        Assert.Equal("PERSONAL_ONLY", export.Json!["scope"]!.GetValue<string>());
        Assert.Equal("READY", export.Json["status"]!.GetValue<string>());
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.audit_event WHERE action = 'privacy.request_closed'"));
        Assert.Equal("UNSUPPORTED_FORMAT", (await CreateAsync(c.Session, new JsonObject { ["type"] = "EXPORT", ["format"] = "CSV" })).FieldErrorCode("format"));
    }

    [Fact]
    public async Task Cancel_inside_the_window_then_after_it_is_a_409_and_the_worker_anonymizes_without_touching_the_baby()
    {
        var (owner, baby, c) = await ScenarioAsync();
        var first = await CreateAsync(c.Session, new JsonObject { ["type"] = "ANONYMIZATION", ["confirm"] = true });
        var id = Guid.Parse(first.Json!["id"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NoContent, (await Api.DeleteAsync($"{Path}/{id}", c.Session.AccessToken)).Status);
        Assert.Equal("CANCELLED", (await Api.GetAsync($"{Path}/{id}", c.Session.AccessToken)).Json!["status"]!.GetValue<string>());
        Assert.Equal("PRIVACY_REQUEST_NOT_CANCELLABLE", (await Api.DeleteAsync($"{Path}/{id}", c.Session.AccessToken)).Code);

        var second = await CreateAsync(c.Session, new JsonObject { ["type"] = "ANONYMIZATION", ["confirm"] = true });
        var id2 = Guid.Parse(second.Json!["id"]!.GetValue<string>());
        await RunWorkerAsync();   // antes de scheduled_for nada acontece
        Assert.Equal("ACTIVE", await AdminScalarAsync<string>($"SELECT status FROM nina.app_user WHERE id = '{c.Session.UserId}'"));

        await ExpirePrivacyWindowAsync(id2);
        Assert.Equal("PRIVACY_REQUEST_NOT_CANCELLABLE", (await Api.DeleteAsync($"{Path}/{id2}", c.Session.AccessToken)).Code);
        await RunWorkerAsync();

        Assert.Equal("DELETED", await AdminScalarAsync<string>($"SELECT status FROM nina.app_user WHERE id = '{c.Session.UserId}'"));
        Assert.Null(await AdminScalarAsync<string>($"SELECT email FROM nina.app_user WHERE id = '{c.Session.UserId}'"));
        Assert.Equal("COMPLETED", await AdminScalarAsync<string>($"SELECT status FROM nina.privacy_request WHERE id = '{id2}'"));
        Assert.Equal(0L, await AdminCountAsync($"SELECT count(*) FROM nina.auth_session WHERE user_id = '{c.Session.UserId}'"));
        Assert.Equal(0L, await AdminCountAsync($"SELECT count(*) FROM nina.caregiver_membership WHERE user_id = '{c.Session.UserId}'"));
        // o bebê e os eventos seguem para o Owner; a autoria da pessoa foi anonimizada
        Assert.Null(await AdminScalarAsync<DateTime?>($"SELECT deleted_at FROM nina.baby WHERE id = '{baby}'"));
        Assert.Equal(2L, await AdminCountAsync($"SELECT count(*) FROM nina.sleep_session WHERE baby_id = '{baby}'"));
        Assert.Equal(0L, await AdminCountAsync($"SELECT count(*) FROM nina.sleep_session WHERE created_by = '{c.Session.UserId}'"));
        Assert.Equal(HttpStatusCode.OK, (await Api.GetAsync($"/v1/babies/{baby}", owner.AccessToken)).Status);
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.audit_event WHERE action = 'privacy.erasure_completed'"));
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.outbox_message WHERE event_type = 'PersonalDataErased'"));
    }

    [Fact]
    public async Task List_pages_by_opaque_token_and_other_peoples_requests_are_a_uniform_404()
    {
        var (owner, _, c) = await ScenarioAsync();
        var a = await CreateAsync(c.Session, new JsonObject { ["type"] = "ACCESS" });
        await CreateAsync(c.Session, new JsonObject { ["type"] = "CORRECTION" });
        var page1 = await Api.GetAsync($"{Path}?limit=1", c.Session.AccessToken);
        Assert.True(page1.Json!["page"]!["has_more"]!.GetValue<bool>());
        var token = page1.Json["page"]!["next_page_token"]!.GetValue<string>();
        var page2 = await Api.GetAsync($"{Path}?limit=1&page_token={Uri.EscapeDataString(token)}", c.Session.AccessToken);
        Assert.False(page2.Json!["page"]!["has_more"]!.GetValue<bool>());
        Assert.NotEqual(page1.Json["items"]![0]!["id"]!.ToString(), page2.Json["items"]![0]!["id"]!.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.GetAsync($"{Path}?limit=1&page_token={Uri.EscapeDataString(token)}", owner.AccessToken)).Status);   // token de outra pessoa
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.GetAsync($"{Path}?limit=0", c.Session.AccessToken)).Status);

        var id = a.Json!["id"]!.GetValue<string>();
        foreach (var target in new[] { id, Guid.NewGuid().ToString() })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync($"{Path}/{target}", owner.AccessToken)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Api.DeleteAsync($"{Path}/{target}", owner.AccessToken)).Status);
        }

        Assert.Empty((await Api.GetAsync(Path, owner.AccessToken)).Json!["items"]!.AsArray());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.GetAsync(Path)).Status);
    }
}
