using Nina.SharedKernel.Data;
using Npgsql;
using NpgsqlTypes;

namespace Nina.SleepIntelligence.Persistence;

internal sealed record BabyRow(DateOnly BirthDate, DateOnly? DueDate, string TimeZoneId, DateTimeOffset CreatedAt);

internal sealed record PreferenceRow(Guid Id, long Version, int? TargetNapCount, TimeOnly? BedtimeFrom, TimeOnly? BedtimeTo, DateTimeOffset UpdatedAt)
{
    public SleepPreferences ToPreferences() => new(TargetNapCount, BedtimeFrom, BedtimeTo);
}

/// <summary>SQL do módulo. Funciona sob <c>nina_app</c> (RLS por <c>nina.user_id</c>) e sob <c>nina_worker</c> (política própria, sem contexto de usuário).</summary>
internal static class SleepStore
{
    public static Task<BabyRow?> GetBabyAsync(DbTx tx, Guid babyId) =>
        tx.QueryFirstAsync(
            "SELECT birth_date, due_date, timezone::text, created_at FROM nina.baby WHERE id = @baby AND deleted_at IS NULL AND birth_date IS NOT NULL",
            r => new BabyRow(r.GetFieldValue<DateOnly>(0), r.IsDBNull(1) ? null : r.GetFieldValue<DateOnly>(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3)),
            Db.Uuid("baby", babyId));

    /// <summary>
    /// Sequência de sincronização do bebê (<c>inputs_version</c>). O usuário usa <c>nina.sync_head</c> (definer, confere o vínculo);
    /// o worker lê <c>baby_sync_head</c> (SELECT concedido, política <c>worker_all</c>). Lida ANTES dos dados: o cálculo é, no mínimo, tão novo
    /// quanto a versão informada.
    /// </summary>
    public static async Task<long> GetHeadAsync(DbTx tx, Guid babyId, bool system) =>
        await tx.ScalarAsync<long?>(
            system ? "SELECT last_sequence FROM nina.baby_sync_head WHERE baby_id = @baby" : "SELECT last_sequence FROM nina.sync_head(@baby)",
            Db.Uuid("baby", babyId)) ?? 0;

    /// <summary>Janela (meses, idade cronológica) em que a idade corrigida se aplica: <c>age.corrected_window_months</c> (padrão 24).</summary>
    public static async Task<int> GetCorrectedWindowMonthsAsync(DbTx tx) =>
        await tx.ScalarAsync<int?>("SELECT nina.param_int('age.corrected_window_months', 24)") ?? 24;

    public static async Task<PreferenceRow?> GetPreferencesAsync(DbTx tx, Guid babyId, bool forUpdate) =>
        await tx.QueryFirstAsync(
            "SELECT id, version, target_nap_count, bedtime_from, bedtime_to, updated_at FROM nina.sleep_schedule_preference WHERE baby_id = @baby AND deleted_at IS NULL"
            + (forUpdate ? " FOR UPDATE" : string.Empty),
            MapPreference,
            Db.Uuid("baby", babyId));

    public static async Task<PreferenceRow?> TryInsertPreferencesAsync(DbTx tx, Guid babyId, SleepPreferences prefs) =>
        await tx.QueryFirstAsync(
            """
            INSERT INTO nina.sleep_schedule_preference (id, baby_id, target_nap_count, bedtime_from, bedtime_to)
            VALUES (@id, @baby, @nap, @from, @to)
            ON CONFLICT (baby_id) DO NOTHING
            RETURNING id, version, target_nap_count, bedtime_from, bedtime_to, updated_at
            """,
            MapPreference,
            Db.Uuid("id", Guid.NewGuid()),
            Db.Uuid("baby", babyId),
            Db.P("nap", (short?)prefs.TargetNapCount, NpgsqlDbType.Smallint),
            Db.P("from", prefs.BedtimeFrom, NpgsqlDbType.Time),
            Db.P("to", prefs.BedtimeTo, NpgsqlDbType.Time));

    public static async Task<PreferenceRow> UpdatePreferencesAsync(DbTx tx, Guid babyId, Guid id, SleepPreferences prefs) =>
        await tx.QueryFirstAsync(
            """
            UPDATE nina.sleep_schedule_preference
               SET target_nap_count = @nap, bedtime_from = @from, bedtime_to = @to
             WHERE baby_id = @baby AND id = @id AND deleted_at IS NULL
            RETURNING id, version, target_nap_count, bedtime_from, bedtime_to, updated_at
            """,
            MapPreference,
            Db.Uuid("id", id),
            Db.Uuid("baby", babyId),
            Db.P("nap", (short?)prefs.TargetNapCount, NpgsqlDbType.Smallint),
            Db.P("from", prefs.BedtimeFrom, NpgsqlDbType.Time),
            Db.P("to", prefs.BedtimeTo, NpgsqlDbType.Time))
        ?? throw Nina.SharedKernel.Http.ProblemException.NotFound();

    /// <summary>Histórico de sono para o motor: sessões vivas (sem tombstone) da janela mais as em aberto. Só colunas necessárias, sem notas (PII).</summary>
    public static Task<List<SleepRecord>> GetHistoryAsync(DbTx tx, Guid babyId, DateTimeOffset since, int maxRows) =>
        tx.QueryAsync(
            """
            SELECT id, start_at, end_at, sleep_type, tz::text
              FROM nina.sleep_session
             WHERE baby_id = @baby AND deleted_at IS NULL AND (start_at >= @since OR end_at IS NULL)
             ORDER BY start_at DESC, id
             LIMIT @max
            """,
            r => new SleepRecord(
                r.GetGuid(0),
                r.GetFieldValue<DateTimeOffset>(1),
                r.IsDBNull(2) ? null : r.GetFieldValue<DateTimeOffset>(2),
                r.GetString(3) == "NIGHT" ? SleepKind.Night : SleepKind.Nap,
                r.GetString(4)),
            Db.Uuid("baby", babyId),
            Db.Timestamp("since", since),
            Db.P("max", maxRows, NpgsqlDbType.Integer));

    private static PreferenceRow MapPreference(NpgsqlDataReader r) => new(
        r.GetGuid(0),
        r.GetInt64(1),
        r.IsDBNull(2) ? null : r.GetInt16(2),
        r.IsDBNull(3) ? null : r.GetFieldValue<TimeOnly>(3),
        r.IsDBNull(4) ? null : r.GetFieldValue<TimeOnly>(4),
        r.GetFieldValue<DateTimeOffset>(5));
}
