using System.Net;
using Nina.Tracking.Tests.Infrastructure;
using Npgsql;

namespace Nina.SleepApi.Tests;

/// <summary><c>GET /reference-data</c>: catálogos, políticas e limites vindos de <c>app_parameter</c>; cache por ETag; e o seed que o Tracking lê.</summary>
public sealed class ReferenceDataTests(PostgresFixture postgres) : SleepTestBase(postgres)
{
    private async Task<ApiResponse> ReferenceAsync(Session s, string? ifNoneMatch = null) =>
        await Api.SendAsync(HttpMethod.Get, "/v1/reference-data", null, s.AccessToken, ifNoneMatch is null ? null : r => r.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch));

    [Fact]
    public async Task The_response_matches_the_contract_and_carries_the_seeded_catalogs_policies_and_limits()
    {
        var user = await UserAsync();

        var response = await ReferenceAsync(user);

        AssertStatus(HttpStatusCode.OK, response);
        OpenApiContract.AssertValid("ReferenceData", response.Json);
        var json = response.Json!;
        Assert.Equal("2026.10.1", json["version"]!.GetValue<string>());
        Assert.Equal(["WET", "DIRTY", "MIXED", "DRY", "UNSPECIFIED"], json["diaper_types"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(["BREASTFEEDING", "BOTTLE", "SOLID", "OTHER"], json["feeding_types"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(["BREAST_MILK", "FORMULA", "MIXED", "OTHER", "UNSPECIFIED"], json["milk_types"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(["CRIB", "LAP", "STROLLER"], json["sleep_methods"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var policies = json["policies"]!;
        Assert.Equal("ACCEPT_AND_WARN", policies["sleep_overlap_policy"]!.GetValue<string>());
        Assert.Equal("CASCADE", policies["account_deletion_policy"]!.GetValue<string>());
        Assert.Equal(7, policies["deletion_grace_days"]!.GetValue<int>());
        Assert.Equal(24, policies["corrected_age_max_months"]!.GetValue<int>());
        Assert.Equal(15, policies["privacy_request_sla_days"]!.GetValue<int>());
        Assert.Equal(48, policies["privacy_request_ack_hours"]!.GetValue<int>());
    }

    [Fact]
    public async Task Limits_publish_every_parameter_the_tracking_module_reads_with_the_seeded_values()
    {
        var user = await UserAsync();

        var limits = (await ReferenceAsync(user)).Json!["limits"]!;

        Assert.Equal(86400, limits["sync_max_clock_skew_seconds"]!.GetValue<int>());
        Assert.Equal(20000, limits["sync_max_events_per_baby_per_day"]!.GetValue<int>());
        Assert.Equal(250000, limits["sync_max_entities_per_baby"]!.GetValue<int>());
        Assert.Equal(500, limits["bottle_volume_ml_max"]!.GetValue<int>());
        Assert.Equal(500, limits["pumping_volume_ml_max"]!.GetValue<int>());
        Assert.Equal(3, limits["aggregates_min_days_required"]!.GetValue<int>());
        Assert.Equal(240, limits["night_awakenings_min_session_minutes"]!.GetValue<int>());
        Assert.Equal(500, limits["notes_max_length"]!.GetValue<int>());
        Assert.Equal(100, limits["sync_max_mutations_per_push"]!.GetValue<int>());
        Assert.Equal(262144, limits["sync_max_payload_bytes"]!.GetValue<int>());
        Assert.Equal(10, limits["password_min_length"]!.GetValue<int>());
        Assert.Equal(128, limits["password_max_length"]!.GetValue<int>());
        Assert.Equal(300, limits["reauth_token_ttl_seconds"]!.GetValue<int>());
        Assert.Equal(20, limits["invitations_max_per_owner_per_day"]!.GetValue<int>());
        Assert.Equal(90, limits["sync_tombstone_retention_days"]!.GetValue<int>());
        Assert.Equal(7, limits["invitation_ttl_days"]!.GetValue<int>());
    }

    [Fact]
    public async Task Every_published_limit_is_the_value_the_server_really_applies_a_bottle_over_the_seeded_limit_is_rejected_by_push()
    {
        var user = await UserAsync();
        var baby = await BabyOfAgeAsync(user, 100);
        var limit = (await ReferenceAsync(user)).Json!["limits"]!["bottle_volume_ml_max"]!.GetValue<int>();

        var ok = await PushOkAsync(user, Mut.Create(Mut.Feeding, baby, Guid.NewGuid(), Mut.BottleData(T0, volumeMl: limit)));
        var over = await PushOkAsync(user, Mut.Create(Mut.Feeding, baby, Guid.NewGuid(), Mut.BottleData(T0.AddHours(1), volumeMl: limit + 1)));

        Assert.Equal("APPLIED", ok[0].Status());
        Assert.Equal("REJECTED", over[0].Status());
        await SetParameterAsync("limits.bottle_volume_ml_max", "800", "INT");
        Assert.Equal(800, (await ReferenceAsync(user)).Json!["limits"]!["bottle_volume_ml_max"]!.GetValue<int>());
        var raised = await PushOkAsync(user, Mut.Create(Mut.Feeding, baby, Guid.NewGuid(), Mut.BottleData(T0.AddHours(2), volumeMl: 800)));
        Assert.Equal("APPLIED", raised[0].Status());
    }

    [Fact]
    public async Task A_changed_parameter_shows_up_immediately_and_changes_the_etag()
    {
        var user = await UserAsync();
        var before = await ReferenceAsync(user);

        await SetParameterAsync("privacy.deletion_grace_days", "14", "INT");
        await SetParameterAsync("age.corrected_window_months", "36", "INT");
        await SetParameterAsync("sleep.overlap_policy", "\"REJECT\"", "STRING");
        var after = await ReferenceAsync(user);

        Assert.Equal(14, after.Json!["policies"]!["deletion_grace_days"]!.GetValue<int>());
        Assert.Equal(36, after.Json["policies"]!["corrected_age_max_months"]!.GetValue<int>());
        Assert.Equal("REJECT", after.Json["policies"]!["sleep_overlap_policy"]!.GetValue<string>());
        OpenApiContract.AssertValid("ReferenceData", after.Json);
        Assert.NotEqual(ETag(before), ETag(after));
    }

    [Fact]
    public async Task A_catalog_edit_is_published_and_a_missing_parameter_falls_back_to_the_documented_default()
    {
        var user = await UserAsync();
        await SetParameterAsync("reference.sleep_methods", """["CRIB","LAP","STROLLER","CAR"]""", "JSON");
        await AdminExecAsync("SELECT set_config('nina.user_id', gen_random_uuid()::text, true); DELETE FROM nina.app_parameter WHERE param_key IN ('reference.version', 'limits.aggregates_min_days_required')");

        var json = (await ReferenceAsync(user)).Json!;

        Assert.Equal(["CRIB", "LAP", "STROLLER", "CAR"], json["sleep_methods"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal("2026.10.1", json["version"]!.GetValue<string>());
        Assert.Equal(3, json["limits"]!["aggregates_min_days_required"]!.GetValue<int>());
        OpenApiContract.AssertValid("ReferenceData", json);
    }

    [Fact]
    public async Task The_endpoint_is_cacheable_by_etag_and_private()
    {
        var user = await UserAsync();

        var first = await ReferenceAsync(user);
        var cached = await ReferenceAsync(user, ETag(first));
        var weak = await ReferenceAsync(user, "W/" + ETag(first));
        var list = await ReferenceAsync(user, "\"other\", " + ETag(first));
        var stale = await ReferenceAsync(user, "\"other\"");

        // Cache-Control: o middleware de segurança (SEC-065) força no-store em toda resposta; o cache por ETag/If-None-Match segue valendo.
        Assert.Matches("^\"[0-9a-f]{16}\"$", ETag(first)!);
        Assert.Equal(ETag(first), ETag(await ReferenceAsync(user)));                        // estável enquanto a configuração não muda
        AssertStatus(HttpStatusCode.NotModified, cached);
        Assert.Null(cached.Json);
        AssertStatus(HttpStatusCode.NotModified, weak);
        AssertStatus(HttpStatusCode.NotModified, list);
        AssertStatus(HttpStatusCode.OK, stale);
    }

    [Fact]
    public async Task The_endpoint_requires_authentication_and_publishes_no_per_user_data()
    {
        var a = await UserAsync();
        var b = await UserAsync();

        AssertStatus(HttpStatusCode.Unauthorized, await Api.GetAsync("/v1/reference-data"));
        Assert.Equal((await ReferenceAsync(a)).Json!.ToJsonString(), (await ReferenceAsync(b)).Json!.ToJsonString());
    }

    // ------------------------------------------------------------------ seed e validação no banco

    [Theory]
    [InlineData("limits.bottle_volume_ml_max", "0")]
    [InlineData("limits.bottle_volume_ml_max", "5001")]
    [InlineData("limits.pumping_volume_ml_max", "-1")]
    [InlineData("limits.pumping_volume_ml_max", "1.5")]
    [InlineData("limits.sync_max_clock_skew_seconds", "-1")]
    [InlineData("limits.sync_max_events_per_baby_per_day", "0")]
    [InlineData("limits.sync_max_entities_per_baby", "0")]
    [InlineData("limits.aggregates_min_days_required", "0")]
    [InlineData("limits.aggregates_min_days_required", "32")]
    [InlineData("privacy.request_ack_hours", "0")]
    public async Task The_database_rejects_out_of_range_limits_so_a_bad_edit_never_reaches_production(string key, string value)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => SetParameterAsync(key, value, "INT"));
        Assert.Equal("23514", ex.SqlState);
    }

    [Theory]
    [InlineData("reference.diaper_types", "[]", "JSON")]
    [InlineData("reference.diaper_types", """{"a":1}""", "JSON")]
    [InlineData("reference.feeding_types", "[1,2]", "JSON")]
    [InlineData("reference.milk_types", """[""]""", "JSON")]
    [InlineData("reference.sleep_methods", """["CRIB",null]""", "JSON")]
    [InlineData("reference.version", "\"\"", "STRING")]
    public async Task The_database_rejects_malformed_catalogs(string key, string value, string type)
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => SetParameterAsync(key, value, type));
        Assert.Equal("23514", ex.SqlState);
    }
}
