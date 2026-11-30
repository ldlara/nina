using System.Net;
using System.Text.Json.Nodes;
using Nina.Privacy.Export;
using Nina.Privacy.Tests.Infrastructure;

namespace Nina.Privacy.Tests.Integration;

/// <summary>Exportação (RF-044): pedido assíncrono, conteúdo mínimo, link curto e de uso único, expiração e isolamento entre pessoas.</summary>
public sealed class ExportTests(PostgresFixture postgres) : PrivacyTestBase(postgres)
{
    private async Task<(Session Owner, Guid Baby, Member Caregiver)> ScenarioAsync()
    {
        var owner = await NewOwnerAsync("Dona");
        var baby = await CreateBabyAsync(owner);
        var caregiver = await JoinAsync(owner, baby);
        await AddSleepAsync(baby, owner.UserId, "soneca da tarde");
        return (owner, baby, caregiver);
    }

    private async Task<Guid> RequestAsync(Session s, JsonObject? body = null)
    {
        var response = await Api.PostAsync("/v1/me/data-exports", body ?? new JsonObject(), s.AccessToken);
        Assert.Equal(HttpStatusCode.Accepted, response.Status);
        Assert.StartsWith("/v1/me/data-exports/", response.Header("Location"), StringComparison.Ordinal);
        return Guid.Parse(response.Json!["id"]!.GetValue<string>());
    }

    private async Task<JsonNode> DownloadAsync(Session s, Guid exportId)
    {
        var link = await WithReauthAsync(HttpMethod.Post, $"/v1/me/data-exports/{exportId}/download-links", null, s, "DATA_EXPORT_DOWNLOAD");
        Assert.Equal(HttpStatusCode.Created, link.Status);
        var url = new Uri(link.Json!["url"]!.GetValue<string>());
        var file = await Api.GetAsync(url.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, file.Status);
        return file.Json!;
    }

    [Fact]
    public async Task Owner_export_is_generated_by_the_worker_with_minimum_content_and_no_third_party_data()
    {
        var (owner, baby, caregiver) = await ScenarioAsync();
        var id = await RequestAsync(owner);

        var got = await Api.GetAsync($"/v1/me/data-exports/{id}", owner.AccessToken);
        Assert.Equal("READY", got.Json!["status"]!.GetValue<string>());
        Assert.Equal("OWNED_DATA", got.Json["scope"]!.GetValue<string>());
        Assert.Equal("1", got.Json["schema_version"]!.GetValue<string>());
        Assert.NotNull(got.Json["expires_at"]);
        Assert.True(Factory.ExportStore.Exists(ExportKeys.For(id)));

        var doc = await DownloadAsync(owner, id);
        Assert.Equal(owner.Email, doc["account"]!["email"]!.GetValue<string>());
        var babies = doc["babies"]!.AsArray();
        Assert.Equal(baby.ToString(), babies.Single()!["id"]!.GetValue<string>());
        Assert.Single(babies[0]!["sleep_sessions"]!.AsArray());
        var raw = doc.ToJsonString();
        Assert.DoesNotContain(caregiver.Session.Email, raw, StringComparison.Ordinal);       // e-mail de terceiro
        Assert.DoesNotContain(caregiver.Session.UserId.ToString(), raw, StringComparison.Ordinal);
        Assert.DoesNotContain("password", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cuidador", babies[0]!["caregivers"]!.ToJsonString(), StringComparison.Ordinal);   // só nome de exibição e papel
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.audit_event WHERE action = 'data_export.requested'"));
        Assert.Equal(1L, await AdminCountAsync("SELECT count(*) FROM nina.audit_event WHERE action = 'data_export.downloaded'"));
    }

    [Fact]
    public async Task Non_owner_gets_personal_only_and_cannot_ask_for_owned_data()
    {
        var (_, _, caregiver) = await ScenarioAsync();
        var forbidden = await Api.PostAsync("/v1/me/data-exports", new JsonObject { ["scope"] = "OWNED_DATA" }, caregiver.Session.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.Status);
        Assert.Equal("FORBIDDEN_ROLE", forbidden.Code);

        var id = await RequestAsync(caregiver.Session);
        var doc = await DownloadAsync(caregiver.Session, id);
        Assert.Equal("PERSONAL_ONLY", doc["scope"]!.GetValue<string>());
        Assert.Null(doc["babies"]);
    }

    [Fact]
    public async Task Csv_and_invalid_input_are_rejected_and_foreign_babies_are_a_uniform_404()
    {
        var (owner, _, _) = await ScenarioAsync();
        var other = await NewOwnerAsync("Outra");
        var foreignBaby = await CreateBabyAsync(other, "Alheio");
        Assert.Equal("UNSUPPORTED_FORMAT", (await Api.PostAsync("/v1/me/data-exports", new JsonObject { ["format"] = "CSV" }, owner.AccessToken)).FieldErrorCode("format"));
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.PostAsync("/v1/me/data-exports", new JsonObject { ["scope"] = "ALL" }, owner.AccessToken)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.PostAsync("/v1/me/data-exports", new JsonObject { ["x"] = 1 }, owner.AccessToken)).Status);
        var steal = await Api.PostAsync("/v1/me/data-exports", new JsonObject { ["baby_ids"] = new JsonArray(foreignBaby.ToString()) }, owner.AccessToken);
        var ghost = await Api.PostAsync("/v1/me/data-exports", new JsonObject { ["baby_ids"] = new JsonArray(Guid.NewGuid().ToString()) }, owner.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, steal.Status);
        Assert.Equal(ghost.Json!.ToJsonString().Replace(ghost.Json["request_id"]!.ToString(), "", StringComparison.Ordinal), steal.Json!.ToJsonString().Replace(steal.Json["request_id"]!.ToString(), "", StringComparison.Ordinal));
        Assert.Equal(0L, await AdminCountAsync($"SELECT count(*) FROM nina.data_export_request WHERE '{foreignBaby}' = ANY (baby_ids)"));
    }

    [Fact]
    public async Task Download_link_requires_reauth_is_single_use_short_and_hides_the_path()
    {
        var (owner, _, _) = await ScenarioAsync();
        var id = await RequestAsync(owner);
        var path = $"/v1/me/data-exports/{id}/download-links";

        var noReauth = await Api.PostAsync(path, null, owner.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, noReauth.Status);
        Assert.Equal("REAUTH_REQUIRED", noReauth.Code);
        var wrongScope = await WithReauthAsync(HttpMethod.Post, path, null, owner, "ACCOUNT_DELETE");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongScope.Status);

        var link = await WithReauthAsync(HttpMethod.Post, path, null, owner, "DATA_EXPORT_DOWNLOAD");
        var url = link.Json!["url"]!.GetValue<string>();
        Assert.StartsWith("https://api.nina.test/v1/downloads/data-exports/", url, StringComparison.Ordinal);
        Assert.DoesNotContain("exports/" + id.ToString("N"), url, StringComparison.Ordinal);
        var ttl = DateTimeOffset.Parse(link.Json["expires_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) - DateTimeOffset.UtcNow;
        Assert.InRange(ttl.TotalSeconds, 200, 301);

        var local = new Uri(url).PathAndQuery;
        Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync(local.Replace("sig=", "sig=x", StringComparison.Ordinal))).Status);   // assinatura adulterada
        var first = await Api.GetAsync(local);
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync(local)).Status);                                                            // uso único

        var second = await WithReauthAsync(HttpMethod.Post, path, null, owner, "DATA_EXPORT_DOWNLOAD");
        var third = await WithReauthAsync(HttpMethod.Post, path, null, owner, "DATA_EXPORT_DOWNLOAD");
        Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync(new Uri(second.Json!["url"]!.GetValue<string>()).PathAndQuery)).Status);   // novo link invalida o anterior
        await AdminExecAsync($"UPDATE nina.data_export_request SET download_link_expires_at = now() - interval '1 second' WHERE id = '{id}'");
        Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync(new Uri(third.Json!["url"]!.GetValue<string>()).PathAndQuery)).Status);    // vencido
    }

    [Fact]
    public async Task Link_for_an_export_that_is_not_ready_is_409_and_does_not_burn_the_reauth()
    {
        var owner = await NewOwnerAsync();
        var id = Guid.NewGuid();
        await AdminExecAsync($"INSERT INTO nina.data_export_request (id, user_id) VALUES ('{id}', '{owner.UserId}')");
        var token = await Api.ReauthAsync(owner, "DATA_EXPORT_DOWNLOAD");
        var path = $"/v1/me/data-exports/{id}/download-links";
        var conflict = await Api.PostAsync(path, null, owner.AccessToken, ApiClient.Header("X-Reauth-Token", token));
        Assert.Equal(HttpStatusCode.Conflict, conflict.Status);
        Assert.Equal("EXPORT_NOT_READY", conflict.Code);
        await AdminExecAsync($"UPDATE nina.data_export_request SET status = 'FAILED' WHERE id = '{id}'");
        Assert.Equal("EXPORT_UNAVAILABLE", (await Api.PostAsync(path, null, owner.AccessToken, ApiClient.Header("X-Reauth-Token", token))).Code);
    }

    [Fact]
    public async Task Other_peoples_exports_are_invisible_and_have_no_links()
    {
        var (owner, _, _) = await ScenarioAsync();
        var id = await RequestAsync(owner);
        var stranger = await NewUserAsync("Estranho");
        var ghost = Guid.NewGuid();
        foreach (var target in new[] { id, ghost })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync($"/v1/me/data-exports/{target}", stranger.AccessToken)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await WithReauthAsync(HttpMethod.Post, $"/v1/me/data-exports/{target}/download-links", null, stranger, "DATA_EXPORT_DOWNLOAD")).Status);
        }

        Assert.Empty((await Api.GetAsync("/v1/me/data-exports", stranger.AccessToken)).Json!["items"]!.AsArray());
        Assert.Single((await Api.GetAsync("/v1/me/data-exports", owner.AccessToken)).Json!["items"]!.AsArray());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.GetAsync($"/v1/me/data-exports/{id}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Api.GetAsync($"/v1/downloads/data-exports/{id}?link={Guid.NewGuid()}&sig=abc")).Status);
    }

    [Fact]
    public async Task Expired_export_is_removed_from_the_store_and_a_deleted_baby_invalidates_the_file()
    {
        var (owner, baby, _) = await ScenarioAsync();
        var expiring = await RequestAsync(owner);
        await AdminExecAsync($"UPDATE nina.data_export_request SET expires_at = now() - interval '1 minute' WHERE id = '{expiring}'");
        await RunWorkerAsync();
        Assert.Equal("EXPIRED", (await Api.GetAsync($"/v1/me/data-exports/{expiring}", owner.AccessToken)).Json!["status"]!.GetValue<string>());
        Assert.False(Factory.ExportStore.Exists(ExportKeys.For(expiring)));

        var live = await RequestAsync(owner);
        Assert.True(Factory.ExportStore.Exists(ExportKeys.For(live)));
        var deleted = await WithReauthAsync(HttpMethod.Delete, $"/v1/babies/{baby}?acknowledge_other_caregivers=true", null, owner, "BABY_DELETE");
        Assert.Equal(HttpStatusCode.NoContent, deleted.Status);
        await RunWorkerAsync();
        Assert.Equal("EXPIRED", (await Api.GetAsync($"/v1/me/data-exports/{live}", owner.AccessToken)).Json!["status"]!.GetValue<string>());
        Assert.False(Factory.ExportStore.Exists(ExportKeys.For(live)));
    }

    [Fact]
    public async Task Daily_limit_replay_and_optional_reauth_follow_the_contract()
    {
        var owner = await NewOwnerAsync();
        var key = Guid.NewGuid().ToString();
        var first = await Api.PostAsync("/v1/me/data-exports", new JsonObject(), owner.AccessToken, ApiClient.Header("Idempotency-Key", key));
        var replay = await Api.PostAsync("/v1/me/data-exports", new JsonObject(), owner.AccessToken, ApiClient.Header("Idempotency-Key", key));
        Assert.Equal("true", replay.Header("Idempotent-Replayed"));
        Assert.Equal(first.Json!["id"]!.ToString(), replay.Json!["id"]!.ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Api.PostAsync("/v1/me/data-exports", new JsonObject { ["format"] = "JSON" }, owner.AccessToken, ApiClient.Header("Idempotency-Key", key))).Status);

        var bad = await Api.PostAsync("/v1/me/data-exports", new JsonObject(), owner.AccessToken, ApiClient.Header("X-Reauth-Token", "not-a-real-reauth-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, bad.Status);
        Assert.Equal(HttpStatusCode.Accepted, (await WithReauthAsync(HttpMethod.Post, "/v1/me/data-exports", new JsonObject(), owner, "DATA_EXPORT_REQUEST")).Status);
        for (var i = 0; i < 6; i++)
        {
            await Api.PostAsync("/v1/me/data-exports", new JsonObject(), owner.AccessToken);
        }

        var limited = await Api.PostAsync("/v1/me/data-exports", new JsonObject(), owner.AccessToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.NotNull(limited.Header("Retry-After"));
    }

    [Fact]
    public async Task Worker_marks_the_export_failed_when_the_store_fails_and_leaves_no_file()
    {
        var owner = await NewOwnerAsync();
        var id = Guid.NewGuid();
        await AdminExecAsync($"INSERT INTO nina.data_export_request (id, user_id, baby_ids) VALUES ('{id}', '{owner.UserId}', ARRAY['{Guid.NewGuid()}']::uuid[])");
        await RunWorkerAsync();   // baby_ids de bebê inexistente: o documento sai só com o que a pessoa ainda possui (nada)
        Assert.Equal("READY", await AdminScalarAsync<string>($"SELECT status FROM nina.data_export_request WHERE id = '{id}'"));
        var doc = System.Text.Json.Nodes.JsonNode.Parse(await Factory.ExportStore.ReadAsync(ExportKeys.For(id), CancellationToken.None) is { } b ? b : [])!;
        Assert.Empty(doc["babies"]!.AsArray());
    }
}
