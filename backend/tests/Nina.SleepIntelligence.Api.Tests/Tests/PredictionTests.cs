using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

using Nina.SleepIntelligence;
using Nina.Tracking.Tests.Infrastructure;
using Session = Nina.Tracking.Tests.Infrastructure.Session;

namespace Nina.SleepApi.Tests;

/// <summary><c>GET /babies/{id}/predictions/sleep</c> (RF-011..013): cálculo a partir dos registros de Tracking, formato do contrato, derivados e acesso.</summary>
public sealed class PredictionTests(PostgresFixture postgres) : SleepTestBase(postgres)
{
    private async Task<(Session Owner, Guid Baby)> RoutineBabyAsync()
    {
        var owner = await UserAsync();
        var baby = await BabyOfAgeAsync(owner, 270);
        await SeedRoutineAsync(baby);
        return (owner, baby);
    }

    [Fact]
    public async Task A_baby_with_history_gets_next_nap_and_bedtime_in_the_contract_shape()
    {
        var (owner, baby) = await RoutineBabyAsync();

        var response = await PredictionsAsync(owner, baby);

        AssertStatus(HttpStatusCode.OK, response);
        OpenApiContract.AssertValid("SleepPredictionResponse", response.Json);
        Assert.Equal("AVAILABLE", response.Json!["status"]!.GetValue<string>());
        Assert.Equal("prediction.estimate_not_diagnosis", response.Json["disclaimer_key"]!.GetValue<string>());
        var items = response.Json["predictions"]!.AsArray();
        Assert.Equal(["NEXT_NAP", "BEDTIME"], items.Select(p => p!["kind"]!.GetValue<string>()).ToArray());
        var nap = items[0]!;
        Assert.Equal(baby.ToString(), nap["baby_id"]!.GetValue<string>());
        Assert.False(nap["baseline_only"]!.GetValue<bool>());                       // 12 dias de rotina: sai do cold start (D-20)
        Assert.Equal("rules-2026.10.1", nap["model_version"]!.GetValue<string>());
        Assert.Equal(Iso(Now), nap["computed_at"]!.GetValue<string>()[..20]);
        Assert.True(nap["confidence"]!["level"]!.GetValue<string>() is "BUILDING" or "FAIR" or "GOOD");
        Assert.Equal("prediction.explain.history_and_age", nap["explanation"]!["key"]!.GetValue<string>());
        Assert.Equal(8, nap["explanation"]!["params"]!["age_months"]!.GetValue<int>());
        var start = DateTimeOffset.Parse(nap["predicted_start"]!.GetValue<string>());
        var end = DateTimeOffset.Parse(nap["predicted_end"]!.GetValue<string>());
        Assert.True(start > Now && end > start);                                    // faixa no futuro, nunca hora exata
        Assert.Equal(long.Parse((await AdminScalarAsync<long>($"SELECT last_sequence FROM nina.baby_sync_head WHERE baby_id = '{baby}'")).ToString()), nap["inputs_version"]!.GetValue<long>());
        Assert.Equal(nap["inputs_version"]!.GetValue<long>(), nap["version"]!.GetValue<long>());
    }

    [Fact]
    public async Task Predictions_never_create_or_change_sleep_records()
    {
        var (owner, baby) = await RoutineBabyAsync();
        var before = await AdminScalarAsync<string>($"SELECT md5(string_agg(id::text || start_at::text || coalesce(end_at::text, '') || version, ',' ORDER BY id)) FROM nina.sleep_session WHERE baby_id = '{baby}'");

        await PredictionsAsync(owner, baby);
        await PredictionsAsync(owner, baby);

        Assert.Equal(before, await AdminScalarAsync<string>($"SELECT md5(string_agg(id::text || start_at::text || coalesce(end_at::text, '') || version, ',' ORDER BY id)) FROM nina.sleep_session WHERE baby_id = '{baby}'"));
        Assert.Equal(0L, await AdminScalarAsync<long>($"SELECT count(*) FROM nina.sleep_prediction WHERE baby_id = '{baby}'"));
    }

    [Fact]
    public async Task Ids_are_stable_while_inputs_do_not_change_and_change_with_them()
    {
        var (owner, baby) = await RoutineBabyAsync();
        var first = await PredictionsAsync(owner, baby);
        Factory.Time.Advance(TimeSpan.FromMinutes(7));
        var second = await PredictionsAsync(owner, baby);
        Assert.Equal(first.Json!["predictions"]![0]!["id"]!.GetValue<string>(), second.Json!["predictions"]![0]!["id"]!.GetValue<string>());
        Assert.NotEqual(first.Json["predictions"]![0]!["computed_at"]!.GetValue<string>(), second.Json["predictions"]![0]!["computed_at"]!.GetValue<string>());

        await AddSleepAsync(baby, "NAP", Utc(Now.UtcDateTime.Date, 10, 30), Utc(Now.UtcDateTime.Date, 10, 50));
        var third = await PredictionsAsync(owner, baby);

        Assert.NotEqual(first.Json["predictions"]![0]!["id"]!.GetValue<string>(), third.Json!["predictions"]![0]!["id"]!.GetValue<string>());
        Assert.True(third.Json["predictions"]![0]!["inputs_version"]!.GetValue<long>() > first.Json["predictions"]![0]!["inputs_version"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_baby_without_history_gets_the_baseline_by_age_with_low_confidence()
    {
        var owner = await UserAsync();
        var baby = await BabyOfAgeAsync(owner, 270);

        var response = await PredictionsAsync(owner, baby);

        AssertStatus(HttpStatusCode.OK, response);
        OpenApiContract.AssertValid("SleepPredictionResponse", response.Json);
        Assert.Equal("AVAILABLE", response.Json!["status"]!.GetValue<string>());
        var items = response.Json["predictions"]!.AsArray();
        Assert.NotEmpty(items);
        Assert.All(items, p =>
        {
            Assert.True(p!["baseline_only"]!.GetValue<bool>());
            Assert.Equal("BUILDING", p["confidence"]!["level"]!.GetValue<string>());
        });
    }

    [Fact]
    public async Task A_running_timer_is_SLEEPING_without_predictions_and_a_deleted_one_does_not_count()
    {
        var (owner, baby) = await RoutineBabyAsync();
        var open = await AddSleepAsync(baby, "NAP", Utc(Now.UtcDateTime.Date, 10, 40), null);

        var sleeping = await PredictionsAsync(owner, baby);

        OpenApiContract.AssertValid("SleepPredictionResponse", sleeping.Json);
        Assert.Equal("SLEEPING", sleeping.Json!["status"]!.GetValue<string>());
        Assert.Empty(sleeping.Json["predictions"]!.AsArray());

        await AdminExecAsync($"UPDATE nina.sleep_session SET deleted_at = now() WHERE baby_id = '{baby}' AND id = '{open}'");
        var after = await PredictionsAsync(owner, baby);
        Assert.Equal("AVAILABLE", after.Json!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_baby_older_than_the_reference_table_is_INSUFFICIENT_DATA_not_an_error()
    {
        var owner = await UserAsync();
        var baby = await BabyOfAgeAsync(owner, 1500);

        var response = await PredictionsAsync(owner, baby);

        AssertStatus(HttpStatusCode.OK, response);
        OpenApiContract.AssertValid("SleepPredictionResponse", response.Json);
        Assert.Equal("INSUFFICIENT_DATA", response.Json!["status"]!.GetValue<string>());
        Assert.Empty(response.Json["predictions"]!.AsArray());
    }

    [Fact]
    public async Task The_corrected_age_is_derived_from_birth_and_due_date_and_follows_the_database_window()
    {
        var owner = await UserAsync();
        var baby = await BabyOfAgeAsync(owner, 100, dueDaysAgo: 70);               // 30 dias de prematuridade
        var service = Factory.Services.GetRequiredService<ISleepPredictionService>();

        var snapshot = await service.GetForUserAsync(owner.UserId, baby);

        Assert.True(snapshot.Result.Age!.CorrectionApplied);
        // o relógio dos testes é "amanhã": 100 dias de idade viram 101 e a idade corrigida 71 (101 - 30 de prematuridade)
        Assert.Equal(101, snapshot.Result.Age.ChronologicalDays);
        Assert.Equal(71, snapshot.Result.Age.CorrectedDays);

        await SetParameterAsync("age.corrected_window_months", "1", "INT");         // janela de 1 mês: 100 dias já passou
        var narrower = await service.GetForUserAsync(owner.UserId, baby);
        Assert.False(narrower.Result.Age!.CorrectionApplied);
        Assert.Null(narrower.Result.Age.CorrectedDays);                              // null = não se aplica, nunca 0 (ADR-0009)
        Assert.Equal(101, narrower.Result.Age.EffectiveDays);

        var dbAge = await AdminRowsAsync($"SELECT corrected_days, correction_applied FROM nina.age_calculation(current_date - 100, current_date - 70, current_date)");
        Assert.Equal(false, dbAge[0][1]);                                            // o banco e a previsão concordam
    }

    [Fact]
    public async Task Preferences_feed_the_prediction_target_nap_count_zero_removes_the_next_nap()
    {
        var (owner, baby) = await RoutineBabyAsync();
        Assert.Equal("NEXT_NAP", (await PredictionsAsync(owner, baby)).Json!["predictions"]![0]!["kind"]!.GetValue<string>());

        AssertStatus(HttpStatusCode.OK, await PutPrefsAsync(owner, baby, Prefs(naps: 1, from: "19:30", to: "20:30")));
        var response = await PredictionsAsync(owner, baby);

        var kinds = response.Json!["predictions"]!.AsArray().Select(p => p!["kind"]!.GetValue<string>()).ToArray();
        Assert.Equal(["BEDTIME"], kinds);                                            // 1 soneca hoje já cumpre a meta do cuidador
        Assert.Equal("prediction.explain.bedtime_preference", response.Json["predictions"]![0]!["explanation"]!["key"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ acesso

    [Fact]
    public async Task Another_familys_baby_is_404_and_so_is_a_missing_one_without_oracle()
    {
        var (_, baby) = await RoutineBabyAsync();
        var stranger = await UserAsync();

        var foreign = await PredictionsAsync(stranger, baby);
        var missing = await PredictionsAsync(stranger, Guid.NewGuid());

        AssertStatus(HttpStatusCode.NotFound, foreign);
        Assert.Equal("NOT_FOUND", foreign.Code);
        Assert.Equal(foreign.Json!.ToJsonString().Replace(foreign.Json["request_id"]!.GetValue<string>(), string.Empty), missing.Json!.ToJsonString().Replace(missing.Json["request_id"]!.GetValue<string>(), string.Empty));
    }

    [Fact]
    public async Task Any_active_role_reads_and_a_revoked_caregiver_gets_ACCESS_REVOKED()
    {
        var (owner, baby) = await RoutineBabyAsync();
        var readOnly = await UserAsync();
        var caregiver = await UserAsync();
        await MemberAsync(baby, readOnly, "READ_ONLY");
        var link = await MemberAsync(baby, caregiver, "CAREGIVER");

        AssertStatus(HttpStatusCode.OK, await PredictionsAsync(readOnly, baby));
        AssertStatus(HttpStatusCode.OK, await PredictionsAsync(caregiver, baby));
        await RemoveMemberAsync(link, owner);

        var revoked = await PredictionsAsync(caregiver, baby);
        AssertStatus(HttpStatusCode.Forbidden, revoked);
        Assert.Equal("ACCESS_REVOKED", revoked.Code);
    }

    [Fact]
    public async Task Requests_without_a_token_are_401_and_a_non_uuid_baby_id_does_not_route()
    {
        var (owner, baby) = await RoutineBabyAsync();

        AssertStatus(HttpStatusCode.Unauthorized, await Api.GetAsync($"/v1/babies/{baby}/predictions/sleep"));
        AssertStatus(HttpStatusCode.NotFound, await Api.GetAsync("/v1/babies/not-a-uuid/predictions/sleep", owner.AccessToken));
    }
}
