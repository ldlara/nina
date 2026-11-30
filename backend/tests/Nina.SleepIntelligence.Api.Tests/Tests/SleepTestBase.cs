using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Nina.Tracking.Tests.Infrastructure;
using Npgsql;

namespace Nina.SleepApi.Tests;

/// <summary>
/// Base dos testes do módulo: reaproveita a infraestrutura de integração (PostgreSQL real, API in-process como <c>nina_app</c> sob RLS) e acrescenta
/// bebê com idade escolhida, histórico de sono determinístico, flags, o login do papel <c>nina_worker</c> e atalhos das rotas.
/// </summary>
public abstract class SleepTestBase(PostgresFixture postgres) : TrackingTestBase(postgres)
{
    protected const string WorkerPassword = "nina_worker_test_password";

    /// <summary>Instante fixo de "agora" dos testes de previsão: 11:00 UTC de hoje (uma soneca da manhã já registrada, a da tarde ainda por vir).</summary>
    protected DateTimeOffset Now { get; private set; }

    protected string WorkerConnectionString =>
        new NpgsqlConnectionStringBuilder(Database.AppConnectionString) { Username = "nina_worker", Password = WorkerPassword }.ConnectionString;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        // Papéis são globais do cluster: o papel do worker nasce NOLOGIN na migração; a infraestrutura de teste lhe dá login.
        await AdminExecAsync($"ALTER ROLE nina_worker LOGIN PASSWORD '{WorkerPassword}'");
        // FakeTimeProvider só anda para a frente (e os tokens nascem com ele): amanhã às 11:00 UTC é sempre posterior ao relógio real.
        Now = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(11), TimeSpan.Zero);
        Factory.Time.SetUtcNow(Now);
    }

    protected override void Configure(Dictionary<string, string?> settings)
    {
        settings["ConnectionStrings:Worker"] = new NpgsqlConnectionStringBuilder(Database.AppConnectionString) { Username = "nina_worker", Password = WorkerPassword }.ConnectionString;
    }

    // ------------------------------------------------------------------ cenário

    /// <summary>Bebê no fuso <c>UTC</c> (horários dos testes sem conversão), com a idade dada e DPP opcional (dias antes de hoje).</summary>
    protected async Task<Guid> BabyOfAgeAsync(Session owner, int ageDays, int? dueDaysAgo = null, string timezone = "UTC")
    {
        var baby = Guid.NewGuid();
        var due = dueDaysAgo is { } d ? $"current_date - {d}" : "NULL";
        await AdminExecAsync(
            $"""
            INSERT INTO nina.family (id, owner_user_id) VALUES (gen_random_uuid(), '{owner.UserId}') ON CONFLICT (owner_user_id) DO NOTHING;
            INSERT INTO nina.baby (id, family_id, display_name, birth_date, due_date, timezone, created_by, last_modified_by)
              VALUES ('{baby}', (SELECT id FROM nina.family WHERE owner_user_id = '{owner.UserId}'), 'Bebe', current_date - {ageDays}, {due}, '{timezone}', '{owner.UserId}', '{owner.UserId}');
            INSERT INTO nina.caregiver_membership (baby_id, user_id, role, status, accepted_at) VALUES ('{baby}', '{owner.UserId}', 'OWNER', 'ACTIVE', now());
            """);
        return baby;
    }

    protected async Task<Guid> AddSleepAsync(Guid baby, string type, DateTimeOffset start, DateTimeOffset? end)
    {
        var id = Guid.NewGuid();
        await AdminExecAsync(
            "INSERT INTO nina.sleep_session (id, baby_id, start_at, end_at, tz, sleep_type, source) VALUES (@id, @baby, @s, @e, 'UTC', @t, 'MANUAL')",
            new NpgsqlParameter("id", id),
            new NpgsqlParameter("baby", baby),
            new NpgsqlParameter("s", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = start.UtcDateTime },
            new NpgsqlParameter("e", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = end is { } x ? x.UtcDateTime : DBNull.Value },
            new NpgsqlParameter("t", type));
        return id;
    }

    /// <summary>
    /// Rotina estável de um bebê de ~9 meses, em UTC: noite 19:30-06:30, sonecas 09:15-10:15 e 13:00-14:00 (wake windows de 165 min), por
    /// <paramref name="days"/> dias antes de hoje, mais a noite de ontem e a soneca da manhã de hoje (agora = 11:00): falta a segunda soneca e o bedtime.
    /// </summary>
    protected async Task SeedRoutineAsync(Guid baby, int days = 12)
    {
        var today = Now.UtcDateTime.Date;
        for (var back = days; back >= 1; back--)
        {
            var day = today.AddDays(-back);
            await AddSleepAsync(baby, "NIGHT", Utc(day.AddDays(-1), 19, 30), Utc(day, 6, 30));
            await AddSleepAsync(baby, "NAP", Utc(day, 9, 15), Utc(day, 10, 15));
            await AddSleepAsync(baby, "NAP", Utc(day, 13, 0), Utc(day, 14, 0));
        }

        await AddSleepAsync(baby, "NIGHT", Utc(today.AddDays(-1), 19, 30), Utc(today, 6, 30));
        await AddSleepAsync(baby, "NAP", Utc(today, 9, 15), Utc(today, 10, 15));
    }

    protected static DateTimeOffset Utc(DateTime day, int hour, int minute) => new(day.AddHours(hour).AddMinutes(minute), TimeSpan.Zero);

    /// <summary>Altera uma flag como o dono (a trilha de configuração exige ator na sessão, como em <c>SetParameterAsync</c>).</summary>
    protected Task SetFlagAsync(string key, string status) =>
        AdminExecAsync(
            "SELECT set_config('nina.user_id', gen_random_uuid()::text, true); UPDATE nina.feature_flag SET status = @s WHERE flag_key = @k",
            new NpgsqlParameter("k", key), new NpgsqlParameter("s", status));

    // ------------------------------------------------------------------ chamadas

    protected Task<ApiResponse> PredictionsAsync(Session s, Guid baby) => Api.GetAsync($"/v1/babies/{baby}/predictions/sleep", s.AccessToken);

    protected Task<ApiResponse> GetPrefsAsync(Session s, Guid baby) => Api.GetAsync($"/v1/babies/{baby}/sleep-preferences", s.AccessToken);

    protected Task<ApiResponse> PutPrefsAsync(Session s, Guid baby, JsonNode? body, string? ifMatch = null) =>
        Api.SendAsync(HttpMethod.Put, $"/v1/babies/{baby}/sleep-preferences", body, s.AccessToken, IfMatch(ifMatch));

    protected Task<ApiResponse> DeletePrefsAsync(Session s, Guid baby) => Api.SendAsync(HttpMethod.Delete, $"/v1/babies/{baby}/sleep-preferences", null, s.AccessToken);

    protected static JsonObject Prefs(int? naps = null, string? from = null, string? to = null) => new()
    {
        ["target_nap_count"] = naps,
        ["bedtime_from"] = from,
        ["bedtime_to"] = to,
    };

    private static Action<HttpRequestMessage>? IfMatch(string? value) => value is null ? null : r => r.Headers.TryAddWithoutValidation("If-Match", value);

    protected static string? ETag(ApiResponse response) => response.Headers.ETag?.Tag;

    protected static long Version(ApiResponse response) => response.Json!["version"]!.GetValue<long>();

    protected static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    protected static void AssertStatus(HttpStatusCode expected, ApiResponse response) =>
        Assert.True(expected == response.Status, $"esperado {expected}, veio {response.Status}: {response.Json?.ToJsonString()}");
}
