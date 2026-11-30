using System.Text.Json;
using System.Text.Json.Nodes;
using Nina.SharedKernel.Data;
using NpgsqlTypes;

namespace Nina.Privacy.Export;

/// <summary>
/// Monta o documento de exportação (JSON aberto e versionado, privacy-spec 5.4) com o conteúdo MÍNIMO necessário: conta, consentimentos,
/// vínculos, preferências, histórico de pedidos de privacidade e, no escopo <c>OWNED_DATA</c>, os bebês de que a pessoa é Owner ATIVO
/// (conferido de novo na geração) com seus eventos. Nunca inclui credenciais, tokens, e-mail de terceiros, ids de terceiros nem
/// <c>ip_hash</c>; outros cuidadores aparecem só com nome de exibição e papel. Timestamps em UTC. Roda no papel <c>nina_worker</c>.
/// </summary>
public sealed class ExportDocumentBuilder(TimeProvider time)
{
    public const string SchemaVersion = "1";

    public async Task<byte[]> BuildAsync(DbTx tx, Guid userId, IReadOnlyList<Guid> requestedBabies)
    {
        await tx.ExecAsync("SELECT set_config('TimeZone', 'UTC', true)");   // jsonb de timestamptz sai com deslocamento +00:00
        var scope = requestedBabies.Count > 0 ? "OWNED_DATA" : "PERSONAL_ONLY";
        var document = new JsonObject
        {
            ["schema_version"] = SchemaVersion,
            ["generated_at"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["format"] = "JSON",
            ["scope"] = scope,
            ["account"] = await ObjectAsync(tx, AccountSql, userId),
            ["consents"] = await ArrayAsync(tx, ConsentsSql, userId),
            ["sessions"] = await ArrayAsync(tx, SessionsSql, userId),
            ["memberships"] = await ArrayAsync(tx, MembershipsSql, userId),
            ["notification_preferences"] = await ArrayAsync(tx, NotificationPrefsSql, userId),
            ["privacy_requests"] = await ArrayAsync(tx, PrivacyRequestsSql, userId),
            ["account_deletion_requests"] = await ArrayAsync(tx, DeletionRequestsSql, userId),
            ["data_exports"] = await ArrayAsync(tx, ExportsSql, userId),
            ["authorship"] = await ObjectAsync(tx, AuthorshipSql, userId),
        };

        if (scope == "OWNED_DATA")
        {
            document["babies"] = await BabiesAsync(tx, userId, requestedBabies);
        }

        return JsonSerializer.SerializeToUtf8Bytes(document);
    }

    private static async Task<JsonArray> BabiesAsync(DbTx tx, Guid userId, IReadOnlyList<Guid> requested)
    {
        // Só os bebês vivos de que a pessoa AINDA é Owner ativo (o papel pode ter mudado entre o pedido e a geração).
        var owned = await tx.QueryAsync(
            """
            SELECT b.id FROM nina.baby b JOIN nina.caregiver_membership m ON m.baby_id = b.id
             WHERE b.id = ANY (@ids) AND b.deleted_at IS NULL AND m.user_id = @u AND m.role = 'OWNER' AND m.status = 'ACTIVE'
             ORDER BY b.id
            """,
            r => r.GetGuid(0), Db.Uuid("u", userId), Db.P("ids", requested.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        var babies = new JsonArray();
        foreach (var babyId in owned)
        {
            babies.Add(await BabyAsync(tx, userId, babyId));
        }

        return babies;
    }

    private static async Task<JsonNode> BabyAsync(DbTx tx, Guid userId, Guid babyId)
    {
        var baby = await ObjectAsync(tx, BabySql, babyId, userId);
        baby["caregivers"] = await ArrayAsync(tx, CaregiversSql, babyId, userId);
        baby["sleep_sessions"] = await ArrayAsync(tx, SleepSql, babyId, userId);
        baby["wake_events"] = await ArrayAsync(tx, WakeSql, babyId, userId);
        baby["feeding_sessions"] = await ArrayAsync(tx, FeedingSql, babyId, userId);
        baby["pumping_sessions"] = await ArrayAsync(tx, PumpingSql, babyId, userId);
        baby["diaper_events"] = await ArrayAsync(tx, DiaperSql, babyId, userId);
        baby["sleep_schedule_preference"] = await ObjectOrNullAsync(tx, SchedulePreferenceSql, babyId, userId);
        return baby;
    }

    private static async Task<JsonObject> ObjectAsync(DbTx tx, string sql, Guid id, Guid? me = null) =>
        await ObjectOrNullAsync(tx, sql, id, me) as JsonObject ?? new JsonObject();

    private static async Task<JsonNode?> ObjectOrNullAsync(DbTx tx, string sql, Guid id, Guid? me = null) =>
        await ParseAsync(tx, sql, id, me) is { } text ? JsonNode.Parse(text) : null;

    private static async Task<JsonArray> ArrayAsync(DbTx tx, string sql, Guid id, Guid? me = null) =>
        await ParseAsync(tx, sql, id, me) is { } text ? JsonNode.Parse(text)!.AsArray() : new JsonArray();

    private static Task<string?> ParseAsync(DbTx tx, string sql, Guid id, Guid? me) =>
        tx.ScalarAsync<string>(sql, Db.Uuid("id", id), Db.Uuid("me", me ?? id));

    // Cada consulta devolve UM jsonb (texto). @id = usuário (seções da conta) ou bebê; @me = o usuário (para "autoria minha").
    private const string AccountSql =
        """
        SELECT jsonb_build_object('id', u.id, 'email', u.email, 'email_verified', u.email_verified_at IS NOT NULL,
                                  'display_name', u.display_name, 'locale', u.locale, 'timezone', u.timezone::text, 'created_at', u.created_at)::text
          FROM nina.app_user u WHERE u.id = @id
        """;

    private const string ConsentsSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('purpose_key', upper(c.purpose_key), 'policy_version', c.policy_version, 'status', c.status,
                                                     'recorded_at', c.recorded_at, 'source', c.source, 'baby_id', c.subject_baby_id) ORDER BY c.seq), '[]'::jsonb)::text
          FROM nina.consent_record c WHERE c.user_id = @id
        """;

    private const string SessionsSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', s.id, 'device_label', s.device_label, 'platform', s.platform, 'app_version', s.app_version,
                                                     'created_at', s.created_at, 'last_seen_at', s.last_seen_at, 'revoked_at', s.revoked_at) ORDER BY s.created_at), '[]'::jsonb)::text
          FROM nina.auth_session s WHERE s.user_id = @id
        """;

    private const string MembershipsSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('baby_id', m.baby_id, 'role', m.role, 'status', m.status, 'invited_at', m.invited_at,
                                                     'accepted_at', m.accepted_at, 'revoked_at', m.revoked_at) ORDER BY m.invited_at), '[]'::jsonb)::text
          FROM nina.caregiver_membership m WHERE m.user_id = @id
        """;

    private const string NotificationPrefsSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('baby_id', p.baby_id, 'category', p.category, 'enabled', p.enabled, 'lead_time_minutes', p.lead_time_minutes,
                                                     'quiet_hours_start', p.quiet_hours_start, 'quiet_hours_end', p.quiet_hours_end) ORDER BY p.baby_id, p.category), '[]'::jsonb)::text
          FROM nina.notification_preference p WHERE p.user_id = @id
        """;

    private const string PrivacyRequestsSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', p.id, 'type', p.request_type, 'status', p.status, 'requested_at', p.requested_at, 'due_at', p.due_at,
                                                     'scheduled_for', p.scheduled_for, 'completed_at', p.completed_at) ORDER BY p.requested_at), '[]'::jsonb)::text
          FROM nina.privacy_request p WHERE p.user_id = @id
        """;

    private const string DeletionRequestsSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', r.id, 'status', r.status, 'requested_at', r.requested_at, 'scheduled_for', r.scheduled_for,
                                                     'completed_at', r.completed_at, 'cancelled_at', r.cancelled_at) ORDER BY r.requested_at), '[]'::jsonb)::text
          FROM nina.account_deletion_request r WHERE r.user_id = @id
        """;

    private const string ExportsSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', e.id, 'status', e.status, 'requested_at', e.requested_at, 'expires_at', e.expires_at) ORDER BY e.requested_at), '[]'::jsonb)::text
          FROM nina.data_export_request e WHERE e.user_id = @id
        """;

    // Autoria: só contagens (os eventos de bebê são dados do bebê; aqui vai apenas o que a pessoa registrou).
    private const string AuthorshipSql =
        """
        SELECT jsonb_build_object(
          'sleep_sessions',   (SELECT count(*) FROM nina.sleep_session   WHERE created_by = @id AND deleted_at IS NULL),
          'feeding_sessions', (SELECT count(*) FROM nina.feeding_session WHERE created_by = @id AND deleted_at IS NULL),
          'pumping_sessions', (SELECT count(*) FROM nina.pumping_session WHERE created_by = @id AND deleted_at IS NULL),
          'diaper_events',    (SELECT count(*) FROM nina.diaper_event    WHERE created_by = @id AND deleted_at IS NULL),
          'wake_events',      (SELECT count(*) FROM nina.wake_event      WHERE created_by = @id AND deleted_at IS NULL))::text
        """;

    private const string BabySql =
        """
        SELECT jsonb_build_object('id', b.id, 'display_name', b.display_name, 'birth_date', b.birth_date, 'due_date', b.due_date,
                                  'sex', b.sex, 'timezone', b.timezone::text, 'created_at', b.created_at)::text
          FROM nina.baby b WHERE b.id = @id
        """;

    private const string CaregiversSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('display_name', u.display_name, 'role', m.role, 'status', m.status, 'accepted_at', m.accepted_at, 'is_me', m.user_id = @me)
                                  ORDER BY m.invited_at, m.id), '[]'::jsonb)::text
          FROM nina.caregiver_membership m LEFT JOIN nina.app_user u ON u.id = m.user_id
         WHERE m.baby_id = @id AND m.status IN ('ACTIVE', 'PENDING')
        """;

    private const string SleepSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', e.id, 'start_at', e.start_at, 'end_at', e.end_at, 'tz', e.tz::text, 'sleep_type', e.sleep_type,
                                                     'method_or_place', e.method_or_place, 'notes', e.notes, 'source', e.source, 'created_at', e.created_at,
                                                     'authored_by_me', e.created_by = @me) ORDER BY e.start_at, e.id), '[]'::jsonb)::text
          FROM nina.sleep_session e WHERE e.baby_id = @id AND e.deleted_at IS NULL
        """;

    private const string WakeSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', e.id, 'sleep_session_id', e.sleep_session_id, 'started_at', e.started_at, 'ended_at', e.ended_at,
                                                     'tz', e.tz::text, 'source', e.source, 'manually_corrected', e.manually_corrected, 'created_at', e.created_at,
                                                     'authored_by_me', e.created_by = @me) ORDER BY e.started_at, e.id), '[]'::jsonb)::text
          FROM nina.wake_event e WHERE e.baby_id = @id AND e.deleted_at IS NULL
        """;

    private const string FeedingSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', e.id, 'feeding_type', e.feeding_type, 'start_at', e.start_at, 'end_at', e.end_at, 'tz', e.tz::text,
                                                     'side', e.side, 'volume_ml', e.volume_ml, 'milk_type', e.milk_type, 'notes', e.notes, 'created_at', e.created_at,
                                                     'authored_by_me', e.created_by = @me) ORDER BY e.start_at, e.id), '[]'::jsonb)::text
          FROM nina.feeding_session e WHERE e.baby_id = @id AND e.deleted_at IS NULL
        """;

    private const string PumpingSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', e.id, 'start_at', e.start_at, 'end_at', e.end_at, 'tz', e.tz::text, 'volume_ml', e.volume_ml,
                                                     'side', e.side, 'notes', e.notes, 'created_at', e.created_at,
                                                     'authored_by_me', e.created_by = @me) ORDER BY e.start_at, e.id), '[]'::jsonb)::text
          FROM nina.pumping_session e WHERE e.baby_id = @id AND e.deleted_at IS NULL
        """;

    private const string DiaperSql =
        """
        SELECT coalesce(jsonb_agg(jsonb_build_object('id', e.id, 'occurred_at', e.occurred_at, 'tz', e.tz::text, 'diaper_type', e.diaper_type, 'notes', e.notes,
                                                     'created_at', e.created_at, 'authored_by_me', e.created_by = @me) ORDER BY e.occurred_at, e.id), '[]'::jsonb)::text
          FROM nina.diaper_event e WHERE e.baby_id = @id AND e.deleted_at IS NULL
        """;

    private const string SchedulePreferenceSql =
        """
        SELECT jsonb_build_object('target_nap_count', p.target_nap_count, 'bedtime_from', p.bedtime_from, 'bedtime_to', p.bedtime_to)::text
          FROM nina.sleep_schedule_preference p WHERE p.baby_id = @id AND p.deleted_at IS NULL
        """;
}
