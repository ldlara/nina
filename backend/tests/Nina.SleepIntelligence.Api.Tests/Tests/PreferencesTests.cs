using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Nina.Tracking.Tests.Infrastructure;

namespace Nina.SleepIntelligence.Api.Tests;

/// <summary><c>GET|PUT|DELETE /babies/{id}/sleep-preferences</c> (RF-014): substituição do conjunto, reset, versão/ETag, validação, papéis e IDOR.</summary>
public sealed class PreferencesTests(PostgresFixture postgres) : SleepTestBase(postgres)
{
    private async Task<(Session Owner, Guid Baby)> NewBabyAsync()
    {
        var owner = await UserAsync();
        return (owner, await BabyOfAgeAsync(owner, 270));
    }

    [Fact]
    public async Task A_baby_without_saved_preferences_gets_the_age_default_at_version_zero()
    {
        var (owner, baby) = await NewBabyAsync();

        var response = await GetPrefsAsync(owner, baby);

        AssertStatus(HttpStatusCode.OK, response);
        OpenApiContract.AssertValid("SleepPreferences", response.Json);
        Assert.Equal(baby.ToString(), response.Json!["baby_id"]!.GetValue<string>());
        Assert.Null(response.Json["target_nap_count"]);
        Assert.Null(response.Json["bedtime_from"]);
        Assert.Null(response.Json["bedtime_to"]);
        Assert.Equal(0, Version(response));
        Assert.Equal("\"0\"", ETag(response));
    }

    [Fact]
    public async Task Put_saves_the_set_returns_the_contract_shape_and_the_etag_is_the_version()
    {
        var (owner, baby) = await NewBabyAsync();

        var put = await PutPrefsAsync(owner, baby, Prefs(naps: 3, from: "19:30", to: "20:30"));

        AssertStatus(HttpStatusCode.OK, put);
        OpenApiContract.AssertValid("SleepPreferences", put.Json);
        Assert.Equal(3, put.Json!["target_nap_count"]!.GetValue<int>());
        Assert.Equal("19:30", put.Json["bedtime_from"]!.GetValue<string>());
        Assert.Equal("20:30", put.Json["bedtime_to"]!.GetValue<string>());
        Assert.True(Version(put) > 0);
        Assert.Equal($"\"{Version(put)}\"", ETag(put));
        var get = await GetPrefsAsync(owner, baby);
        Assert.Equal(put.Json.ToJsonString(), get.Json!.ToJsonString());
        Assert.Equal(ETag(put), ETag(get));
    }

    [Fact]
    public async Task Put_replaces_the_whole_set_so_omitted_fields_go_back_to_the_default()
    {
        var (owner, baby) = await NewBabyAsync();
        await PutPrefsAsync(owner, baby, Prefs(naps: 3, from: "19:30", to: "20:30"));

        var second = await PutPrefsAsync(owner, baby, new JsonObject { ["target_nap_count"] = 2 });

        AssertStatus(HttpStatusCode.OK, second);
        Assert.Equal(2, second.Json!["target_nap_count"]!.GetValue<int>());
        Assert.Null(second.Json["bedtime_from"]);
        Assert.Null(second.Json["bedtime_to"]);
    }

    [Fact]
    public async Task An_identical_put_is_idempotent_and_creates_no_new_version_or_change_log_entry()
    {
        var (owner, baby) = await NewBabyAsync();
        var first = await PutPrefsAsync(owner, baby, Prefs(naps: 3, from: "19:30", to: "20:30"));
        var changes = await AdminScalarAsync<long>($"SELECT count(*) FROM nina.change_log WHERE baby_id = '{baby}' AND entity_type = 'SLEEP_SCHEDULE_PREFERENCE'");

        var again = await PutPrefsAsync(owner, baby, Prefs(naps: 3, from: "19:30", to: "20:30"));

        Assert.Equal(Version(first), Version(again));
        Assert.Equal(first.Json!["updated_at"]!.GetValue<string>(), again.Json!["updated_at"]!.GetValue<string>());
        Assert.Equal(changes, await AdminScalarAsync<long>($"SELECT count(*) FROM nina.change_log WHERE baby_id = '{baby}' AND entity_type = 'SLEEP_SCHEDULE_PREFERENCE'"));
    }

    [Fact]
    public async Task If_Match_with_a_stale_version_is_412_VERSION_CONFLICT_and_the_current_one_is_accepted()
    {
        var (owner, baby) = await NewBabyAsync();
        var first = await PutPrefsAsync(owner, baby, Prefs(naps: 3), ifMatch: "\"0\"");        // criação: versão 0 = ainda não existe
        AssertStatus(HttpStatusCode.OK, first);
        var current = ETag(first)!;

        var stale = await PutPrefsAsync(owner, baby, Prefs(naps: 2), ifMatch: "\"0\"");
        var ok = await PutPrefsAsync(owner, baby, Prefs(naps: 2), ifMatch: current);
        var wildcard = await PutPrefsAsync(owner, baby, Prefs(naps: 1), ifMatch: "*");
        var malformed = await PutPrefsAsync(owner, baby, Prefs(naps: 1), ifMatch: "abc");

        AssertStatus(HttpStatusCode.PreconditionFailed, stale);
        Assert.Equal("VERSION_CONFLICT", stale.Code);
        AssertStatus(HttpStatusCode.OK, ok);
        Assert.Equal(2, ok.Json!["target_nap_count"]!.GetValue<int>());
        AssertStatus(HttpStatusCode.OK, wildcard);
        AssertStatus(HttpStatusCode.BadRequest, malformed);
        Assert.Equal("INVALID_FORMAT", malformed.FieldErrorCode("If-Match"));
    }

    [Theory]
    [InlineData(9, null, null, "target_nap_count", "SLEEP_PREF_NAP_COUNT_OUT_OF_RANGE")]
    [InlineData(-1, null, null, "target_nap_count", "SLEEP_PREF_NAP_COUNT_OUT_OF_RANGE")]
    [InlineData(null, "19:30", null, "bedtime_to", "SLEEP_PREF_BEDTIME_INCOMPLETE")]
    [InlineData(null, null, "20:30", "bedtime_from", "SLEEP_PREF_BEDTIME_INCOMPLETE")]
    [InlineData(null, "20:30", "19:30", "bedtime_from", "SLEEP_PREF_BEDTIME_ORDER")]
    [InlineData(null, "19:30", "19:30", "bedtime_from", "SLEEP_PREF_BEDTIME_ORDER")]
    [InlineData(null, "03:00", "04:00", "bedtime_from", "SLEEP_PREF_BEDTIME_IMPLAUSIBLE")]
    [InlineData(null, "19:30", "19:40", "bedtime_to", "SLEEP_PREF_BEDTIME_TOO_NARROW")]
    public async Task Implausible_preferences_are_400_with_the_field_and_a_stable_code(int? naps, string? from, string? to, string field, string code)
    {
        var (owner, baby) = await NewBabyAsync();

        var response = await PutPrefsAsync(owner, baby, Prefs(naps, from, to));

        AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("VALIDATION_FAILED", response.Code);
        Assert.Equal(code, response.FieldErrorCode(field));
        Assert.Equal(0, Version(await GetPrefsAsync(owner, baby)));                          // nada foi gravado
    }

    [Theory]
    [InlineData("""{"target_nap_count":"3"}""", "target_nap_count", "INVALID_TYPE")]
    [InlineData("""{"target_nap_count":2.5}""", "target_nap_count", "INVALID_TYPE")]
    [InlineData("""{"bedtime_from":"7pm","bedtime_to":"20:30"}""", "bedtime_from", "INVALID_FORMAT")]
    [InlineData("""{"bedtime_from":"24:00","bedtime_to":"20:30"}""", "bedtime_from", "INVALID_FORMAT")]
    [InlineData("""{"bedtime_from":1930,"bedtime_to":"20:30"}""", "bedtime_from", "INVALID_FORMAT")]
    [InlineData("""{"nap_count":3}""", "nap_count", "UNKNOWN_FIELD")]
    [InlineData("""[1,2]""", "body", "INVALID_BODY")]
    [InlineData("""{"target_nap_count":""", "body", "INVALID_BODY")]
    [InlineData("""null""", "body", "INVALID_BODY")]
    public async Task Malformed_bodies_are_400_without_reaching_the_database(string body, string field, string code)
    {
        var (owner, baby) = await NewBabyAsync();
        using var client = Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/v1/babies/{baby}/sleep-preferences")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", owner.AccessToken);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(code, json["errors"]!.AsArray().First(e => e!["field"]!.GetValue<string>() == field)!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_non_json_content_type_is_415()
    {
        var (owner, baby) = await NewBabyAsync();
        using var client = Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/v1/babies/{baby}/sleep-preferences") { Content = new StringContent("target_nap_count=3", Encoding.UTF8, "text/plain") };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", owner.AccessToken);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Delete_resets_to_the_age_default_stays_idempotent_and_put_works_afterwards()
    {
        var (owner, baby) = await NewBabyAsync();
        var saved = await PutPrefsAsync(owner, baby, Prefs(naps: 3, from: "19:30", to: "20:30"));

        var reset = await DeletePrefsAsync(owner, baby);
        var afterReset = await GetPrefsAsync(owner, baby);
        var resetAgain = await DeletePrefsAsync(owner, baby);
        var afterSecond = await GetPrefsAsync(owner, baby);

        AssertStatus(HttpStatusCode.NoContent, reset);
        OpenApiContract.AssertValid("SleepPreferences", afterReset.Json);
        Assert.Null(afterReset.Json!["target_nap_count"]);
        Assert.Null(afterReset.Json["bedtime_from"]);
        Assert.Null(afterReset.Json["bedtime_to"]);
        Assert.True(Version(afterReset) > Version(saved));                                    // a mudança converge nos aparelhos como nova versão
        AssertStatus(HttpStatusCode.NoContent, resetAgain);
        Assert.Equal(Version(afterReset), Version(afterSecond));                              // idempotente: sem nova versão

        var again = await PutPrefsAsync(owner, baby, Prefs(naps: 2));
        AssertStatus(HttpStatusCode.OK, again);                                               // não há tombstone a ressuscitar
        Assert.Equal(2, again.Json!["target_nap_count"]!.GetValue<int>());
        Assert.Equal(1L, await AdminScalarAsync<long>($"SELECT count(*) FROM nina.sleep_schedule_preference WHERE baby_id = '{baby}'"));
    }

    [Fact]
    public async Task Delete_without_any_saved_preferences_is_204_and_writes_nothing()
    {
        var (owner, baby) = await NewBabyAsync();

        AssertStatus(HttpStatusCode.NoContent, await DeletePrefsAsync(owner, baby));
        Assert.Equal(0L, await AdminScalarAsync<long>($"SELECT count(*) FROM nina.sleep_schedule_preference WHERE baby_id = '{baby}'"));
    }

    [Fact]
    public async Task An_all_null_put_without_saved_preferences_is_a_no_op_at_version_zero()
    {
        var (owner, baby) = await NewBabyAsync();

        var put = await PutPrefsAsync(owner, baby, new JsonObject());

        AssertStatus(HttpStatusCode.OK, put);
        Assert.Equal(0, Version(put));
        Assert.Equal(0L, await AdminScalarAsync<long>($"SELECT count(*) FROM nina.sleep_schedule_preference WHERE baby_id = '{baby}'"));
    }

    [Fact]
    public async Task Saved_preferences_reach_the_devices_through_the_sync_feed_with_the_same_version()
    {
        var (owner, baby) = await NewBabyAsync();
        var put = await PutPrefsAsync(owner, baby, Prefs(naps: 3, from: "19:30", to: "20:30"));

        var (changes, _) = await PullAllAsync(owner, baby);

        var pref = changes.Single(c => c.EntityType() == "SLEEP_PREFERENCES" && c.Op() == "UPSERT");
        Assert.Equal(Version(put), pref["entity"]!["version"]!.GetValue<long>());
        Assert.Equal(3, pref["entity"]!["target_nap_count"]!.GetValue<int>());
        Assert.Equal("19:30", pref["entity"]!["bedtime_from"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ papéis e IDOR

    [Fact]
    public async Task Read_only_reads_but_cannot_write_or_reset()
    {
        var (owner, baby) = await NewBabyAsync();
        await PutPrefsAsync(owner, baby, Prefs(naps: 3));
        var readOnly = await UserAsync();
        await MemberAsync(baby, readOnly, "READ_ONLY");

        AssertStatus(HttpStatusCode.OK, await GetPrefsAsync(readOnly, baby));
        var put = await PutPrefsAsync(readOnly, baby, Prefs(naps: 1));
        var delete = await DeletePrefsAsync(readOnly, baby);

        AssertStatus(HttpStatusCode.Forbidden, put);
        Assert.Equal("FORBIDDEN_ROLE", put.Code);
        AssertStatus(HttpStatusCode.Forbidden, delete);
        Assert.Equal(3, (await GetPrefsAsync(owner, baby)).Json!["target_nap_count"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_caregiver_can_write_and_a_revoked_one_gets_ACCESS_REVOKED_on_every_verb()
    {
        var (owner, baby) = await NewBabyAsync();
        var caregiver = await UserAsync();
        var link = await MemberAsync(baby, caregiver, "CAREGIVER");
        AssertStatus(HttpStatusCode.OK, await PutPrefsAsync(caregiver, baby, Prefs(naps: 2)));
        await RemoveMemberAsync(link, owner);

        foreach (var r in new[] { await GetPrefsAsync(caregiver, baby), await PutPrefsAsync(caregiver, baby, Prefs(naps: 1)), await DeletePrefsAsync(caregiver, baby) })
        {
            AssertStatus(HttpStatusCode.Forbidden, r);
            Assert.Equal("ACCESS_REVOKED", r.Code);
        }

        Assert.Equal(2, (await GetPrefsAsync(owner, baby)).Json!["target_nap_count"]!.GetValue<int>());
    }

    [Fact]
    public async Task Another_familys_baby_is_404_on_every_verb_and_nothing_is_written_or_leaked()
    {
        var (owner, baby) = await NewBabyAsync();
        await PutPrefsAsync(owner, baby, Prefs(naps: 3));
        var stranger = await UserAsync();
        var missing = Guid.NewGuid();

        foreach (var target in new[] { baby, missing })
        {
            var get = await GetPrefsAsync(stranger, target);
            var put = await PutPrefsAsync(stranger, target, Prefs(naps: 1));
            var delete = await DeletePrefsAsync(stranger, target);
            foreach (var r in new[] { get, put, delete })
            {
                AssertStatus(HttpStatusCode.NotFound, r);
                Assert.Equal("NOT_FOUND", r.Code);
            }
        }

        var intact = await GetPrefsAsync(owner, baby);
        Assert.Equal(3, intact.Json!["target_nap_count"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_stranger_with_an_invalid_body_still_gets_404_not_a_validation_error()
    {
        var (_, baby) = await NewBabyAsync();
        var stranger = await UserAsync();

        AssertStatus(HttpStatusCode.NotFound, await PutPrefsAsync(stranger, baby, Prefs(naps: 99)));
    }

    [Fact]
    public async Task Without_a_token_every_verb_is_401()
    {
        var (_, baby) = await NewBabyAsync();
        var path = $"/v1/babies/{baby}/sleep-preferences";

        AssertStatus(HttpStatusCode.Unauthorized, await Api.GetAsync(path));
        AssertStatus(HttpStatusCode.Unauthorized, await Api.SendAsync(HttpMethod.Put, path, Prefs(naps: 1)));
        AssertStatus(HttpStatusCode.Unauthorized, await Api.SendAsync(HttpMethod.Delete, path, null));
    }

    [Fact]
    public async Task The_validator_uses_the_reference_table_limits_not_numbers_in_the_endpoint()
    {
        var (owner, baby) = await NewBabyAsync();

        AssertStatus(HttpStatusCode.OK, await PutPrefsAsync(owner, baby, Prefs(naps: 8)));                       // limite do contrato e da tabela
        AssertStatus(HttpStatusCode.OK, await PutPrefsAsync(owner, baby, Prefs(naps: 0, from: "17:30", to: "23:30")));   // extremos plausíveis (D-21)
        AssertStatus(HttpStatusCode.BadRequest, await PutPrefsAsync(owner, baby, Prefs(null, "17:29", "20:00")));
    }
}
