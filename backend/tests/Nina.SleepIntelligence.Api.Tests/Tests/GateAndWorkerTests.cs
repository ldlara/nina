using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Nina.SleepIntelligence;
using Nina.Tracking.Tests.Infrastructure;
using Session = Nina.Tracking.Tests.Infrastructure.Session;
using Npgsql;

namespace Nina.SleepApi.Tests;

/// <summary>Entitlement por flag (ADR-0005) e a API pública para outros módulos, inclusive com o papel <c>nina_worker</c> (sem HTTP).</summary>
public sealed class GateAndWorkerTests(PostgresFixture postgres) : SleepTestBase(postgres)
{
    private async Task<(Session Owner, Guid Baby)> RoutineBabyAsync()
    {
        var owner = await UserAsync();
        var baby = await BabyOfAgeAsync(owner, 270);
        await SeedRoutineAsync(baby);
        return (owner, baby);
    }

    // ------------------------------------------------------------------ entitlement

    [Fact]
    public async Task The_seed_ships_both_gates_open_so_the_default_product_works()
    {
        Assert.Equal(["sleep.predictions|OPEN", "sleep.preferences|OPEN"], (await AdminRowsAsync("SELECT flag_key || '|' || status FROM nina.feature_flag WHERE flag_key LIKE 'sleep.%' ORDER BY flag_key DESC")).Select(r => (string)r[0]!).ToArray());
    }

    [Fact]
    public async Task A_disabled_flag_is_403_FLAG_OFF_for_predictions_and_preferences()
    {
        var (owner, baby) = await RoutineBabyAsync();
        await SetFlagAsync("sleep.predictions", "DISABLED");
        await SetFlagAsync("sleep.preferences", "DISABLED");

        var predictions = await PredictionsAsync(owner, baby);
        var prefs = await GetPrefsAsync(owner, baby);
        var put = await PutPrefsAsync(owner, baby, Prefs(naps: 2));
        var reset = await DeletePrefsAsync(owner, baby);

        foreach (var r in new[] { predictions, prefs, put, reset })
        {
            AssertStatus(HttpStatusCode.Forbidden, r);
            Assert.Equal("FLAG_OFF", r.Code);
        }
    }

    [Fact]
    public async Task A_gated_flag_needs_the_plan_feature_and_then_the_free_plan_passes()
    {
        var (owner, baby) = await RoutineBabyAsync();
        await SetFlagAsync("sleep.predictions", "GATED");

        var blocked = await PredictionsAsync(owner, baby);
        AssertStatus(HttpStatusCode.Forbidden, blocked);
        Assert.Equal("PREMIUM_REQUIRED", blocked.Code);

        await AdminExecAsync("SELECT set_config('nina.user_id', gen_random_uuid()::text, true); INSERT INTO nina.plan_feature (plan_id, flag_key, enabled) VALUES (1, 'sleep.predictions', true)");
        AssertStatus(HttpStatusCode.OK, await PredictionsAsync(owner, baby));
    }

    [Fact]
    public async Task A_missing_flag_row_means_blocked_like_the_database_convention()
    {
        var (owner, baby) = await RoutineBabyAsync();
        await AdminExecAsync("SELECT set_config('nina.user_id', gen_random_uuid()::text, true); DELETE FROM nina.feature_flag WHERE flag_key = 'sleep.predictions'");

        var response = await PredictionsAsync(owner, baby);

        AssertStatus(HttpStatusCode.Forbidden, response);
        Assert.Equal("FLAG_OFF", response.Code);
    }

    [Fact]
    public async Task A_stranger_gets_404_even_when_the_flag_is_off_so_the_gate_is_no_oracle_about_babies()
    {
        var (_, baby) = await RoutineBabyAsync();
        var stranger = await UserAsync();
        await SetFlagAsync("sleep.predictions", "DISABLED");

        AssertStatus(HttpStatusCode.NotFound, await PredictionsAsync(stranger, baby));
    }

    // ------------------------------------------------------------------ API pública (módulo Notifications, no worker)

    [Fact]
    public async Task The_worker_role_computes_the_same_prediction_without_http_or_a_user()
    {
        var (owner, baby) = await RoutineBabyAsync();
        var http = await PredictionsAsync(owner, baby);
        var service = Factory.Services.GetRequiredService<ISleepPredictionService>();

        var snapshot = await service.GetCurrentAsync(baby);

        Assert.NotNull(snapshot);
        Assert.Equal(baby, snapshot.BabyId);
        Assert.Equal("UTC", snapshot.BabyTimeZoneId);
        Assert.Equal(http.Json!["status"]!.GetValue<string>(), snapshot.Response.Status);
        Assert.Equal(
            http.Json["predictions"]!.AsArray().Select(p => (p!["id"]!.GetValue<string>(), p["kind"]!.GetValue<string>(), p["predicted_start"]!.GetValue<string>())).ToArray(),
            snapshot.Response.Predictions.Select(p => (p.Id.ToString(), p.Kind, p.PredictedStart.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture))).ToArray());
        Assert.Equal(snapshot.Result.Predictions.Count, snapshot.Response.Predictions.Count);
        Assert.Equal(await AdminScalarAsync<long>($"SELECT last_sequence FROM nina.baby_sync_head WHERE baby_id = '{baby}'"), snapshot.InputsVersion);
    }

    [Fact]
    public async Task The_worker_connection_really_is_nina_worker_and_has_no_user_context()
    {
        var (_, baby) = await RoutineBabyAsync();
        await using var connection = new NpgsqlConnection(WorkerConnectionString);
        await connection.OpenAsync();
        await using var who = new NpgsqlCommand("SELECT current_user, coalesce(nina.current_user_id()::text, 'none')", connection);
        await using var reader = await who.ExecuteReaderAsync();
        await reader.ReadAsync();
        Assert.Equal("nina_worker", reader.GetString(0));
        Assert.Equal("none", reader.GetString(1));
        await reader.CloseAsync();

        // o worker lê o necessário (política worker_all) e não tem DML em sleep_session (append-only para ele)
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM nina.sleep_session WHERE baby_id = '{baby}'", connection);
        Assert.True((long)(await count.ExecuteScalarAsync())! > 10);
        await using var write = new NpgsqlCommand($"UPDATE nina.sleep_session SET notes = 'x' WHERE baby_id = '{baby}'", connection);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync());
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task The_as_of_overload_is_reproducible_and_unknown_babies_are_null()
    {
        var (_, baby) = await RoutineBabyAsync();
        var service = Factory.Services.GetRequiredService<ISleepPredictionService>();

        var first = await service.GetAsOfAsync(baby, Now.AddHours(1));
        var second = await service.GetAsOfAsync(baby, Now.AddHours(1));

        Assert.NotNull(first);
        Assert.Equal(first.Result.InputsFingerprint, second!.Result.InputsFingerprint);
        Assert.Equal(first.Response.Predictions.Select(p => (p.Id, p.PredictedStart)), second.Response.Predictions.Select(p => (p.Id, p.PredictedStart)));
        Assert.Null(await service.GetCurrentAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task The_worker_door_without_a_worker_connection_string_fails_loudly()
    {
        using var factory = new ApiFactory(Database.AppConnectionString);          // sem ConnectionStrings:Worker
        var service = factory.Services.GetRequiredService<ISleepPredictionService>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetCurrentAsync(Guid.NewGuid()));

        Assert.Contains("ConnectionStrings:Worker", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_user_door_enforces_membership_and_gate_just_like_http()
    {
        var (owner, baby) = await RoutineBabyAsync();
        var stranger = await UserAsync();
        var service = Factory.Services.GetRequiredService<ISleepPredictionService>();

        Assert.NotNull(await service.GetForUserAsync(owner.UserId, baby));
        var notFound = await Assert.ThrowsAsync<Nina.SharedKernel.Http.ProblemException>(() => service.GetForUserAsync(stranger.UserId, baby));
        Assert.Equal(404, notFound.Status);
    }
}
