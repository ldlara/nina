using Nina.SharedKernel.Data;
using NpgsqlTypes;

namespace Nina.Privacy.Persistence;

public sealed record ExportRow(
    Guid Id,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ExpiresAt,
    int SchemaVersion,
    int BabyCount,
    string? FileRef);

public sealed record DeletionRow(
    Guid Id,
    string Status,
    DateTimeOffset RequestedAt,
    int GraceDays,
    DateTimeOffset ScheduledFor,
    DateTimeOffset? CompletedAt,
    string? PolicyApplied);

public sealed record PrivacyRow(
    Guid Id,
    string Type,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset DueAt,
    DateTimeOffset? ScheduledFor,
    DateTimeOffset? CompletedAt,
    string? ClosedReason,
    Guid? DataExportId,
    bool ScheduledPassed);

public sealed record AuditRow(
    long Id,
    DateTimeOffset OccurredAt,
    Guid? ActorId,
    string? ActorName,
    string Action,
    string? EntityType,
    Guid? EntityId,
    string MetadataJson);

/// <summary>Papel ativo do usuário no bebê (<c>null</c> = sem vínculo ativo) e se já teve vínculo revogado (<c>ACCESS_REVOKED</c>).</summary>
public sealed record BabyAccess(string? Role, bool Revoked);

/// <summary>
/// SQL do módulo Privacy do lado do app (papel <c>nina_app</c>, sob RLS). Escritas privilegiadas só pelas funções definer da migração 0001:
/// o app não apaga nem altera pedidos por conta própria. Cada método roda numa transação com <c>nina.user_id</c> definido.
/// </summary>
public static class PrivacyStore
{
    private const string ExportSelect =
        """
        SELECT e.id, e.status, e.requested_at, e.completed_at, e.expires_at, e.schema_version, cardinality(e.baby_ids), e.file_ref
          FROM nina.data_export_request e
        """;

    private const string DeletionSelect =
        """
        SELECT r.id, r.status, r.requested_at, r.grace_days, r.scheduled_for, r.completed_at, r.policy_applied
          FROM nina.account_deletion_request r
        """;

    private const string PrivacySelect =
        """
        SELECT p.id, p.request_type, p.status, p.requested_at, p.due_at, p.scheduled_for, p.completed_at, p.closed_reason,
               (SELECT e.id FROM nina.data_export_request e WHERE e.privacy_request_id = p.id),
               (p.scheduled_for IS NOT NULL AND p.scheduled_for <= now())
          FROM nina.privacy_request p
        """;

    // ---------------------------------------------------------------- vínculos (Owner)

    /// <summary>Bebês vivos dos quais o usuário é Owner ativo (RLS: só os próprios vínculos).</summary>
    public static Task<List<Guid>> OwnedBabiesAsync(DbTx tx, Guid userId) =>
        tx.QueryAsync(
            """
            SELECT m.baby_id FROM nina.caregiver_membership m JOIN nina.baby b ON b.id = m.baby_id AND b.deleted_at IS NULL
             WHERE m.user_id = @u AND m.role = 'OWNER' AND m.status = 'ACTIVE' ORDER BY m.baby_id
            """,
            r => r.GetGuid(0), Db.Uuid("u", userId));

    /// <summary>Bebês do Owner com outros cuidadores ativos (o Owner enxerga os vínculos do próprio bebê) e a quantidade de pessoas a avisar.</summary>
    public static Task<List<(Guid BabyId, int Others)>> SharedBabiesAsync(DbTx tx, Guid userId) =>
        tx.QueryAsync(
            """
            SELECT o.baby_id, (SELECT count(*) FROM nina.caregiver_membership m
                                WHERE m.baby_id = o.baby_id AND m.status = 'ACTIVE' AND m.user_id <> @u)::int AS others
              FROM nina.caregiver_membership o JOIN nina.baby b ON b.id = o.baby_id AND b.deleted_at IS NULL
             WHERE o.user_id = @u AND o.role = 'OWNER' AND o.status = 'ACTIVE'
             ORDER BY o.baby_id
            """,
            r => (r.GetGuid(0), r.GetInt32(1)), Db.Uuid("u", userId));

    public static async Task<BabyAccess> GetBabyAccessAsync(DbTx tx, Guid userId, Guid babyId)
    {
        var row = await tx.QueryFirstAsync(
            """
            SELECT nina.baby_role(@b),
                   EXISTS (SELECT 1 FROM nina.caregiver_membership m WHERE m.baby_id = @b AND m.user_id = @u AND m.status = 'REVOKED')
            """,
            r => new BabyAccess(r.IsDBNull(0) ? null : r.GetString(0), r.GetBoolean(1)),
            Db.Uuid("b", babyId), Db.Uuid("u", userId));
        return row ?? new BabyAccess(null, false);
    }

    // ---------------------------------------------------------------- exportação

    public static Task<List<ExportRow>> ListExportsAsync(DbTx tx, Guid userId, int take, DateTimeOffset? beforeAt, Guid? beforeId) =>
        tx.QueryAsync(
            ExportSelect + """
             WHERE e.user_id = @u AND (@at::timestamptz IS NULL OR (e.requested_at, e.id) < (@at::timestamptz, @id::uuid))
             ORDER BY e.requested_at DESC, e.id DESC LIMIT @take
            """,
            ReadExport, Db.Uuid("u", userId), Db.Timestamp("at", beforeAt), Db.Uuid("id", beforeId), Db.P("take", take));

    public static Task<ExportRow?> GetExportAsync(DbTx tx, Guid userId, Guid exportId) =>
        tx.QueryFirstAsync(ExportSelect + " WHERE e.user_id = @u AND e.id = @id", ReadExport, Db.Uuid("u", userId), Db.Uuid("id", exportId));

    public static async Task<DateTimeOffset> InsertExportAsync(DbTx tx, Guid userId, Guid exportId, IReadOnlyList<Guid> babyIds, Guid? privacyRequestId) =>
        Utc(await tx.ScalarAsync<DateTime>(
            """
            INSERT INTO nina.data_export_request (id, user_id, baby_ids, privacy_request_id) VALUES (@id, @u, @babies, @pr)
            RETURNING requested_at
            """,
            Db.Uuid("id", exportId), Db.Uuid("u", userId), Db.P("babies", babyIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid),
            Db.Uuid("pr", privacyRequestId)));

    /// <summary>Emite o link (uso único, ≤ 5 min) por função definer; devolve o instante de expiração do BANCO ou <c>null</c> (arquivo não pronto/alheio).</summary>
    public static async Task<DateTimeOffset?> IssueDownloadLinkAsync(DbTx tx, Guid exportId, Guid linkId, int ttlSeconds)
    {
        var expires = await tx.ScalarAsync<DateTime?>(
            "SELECT nina.issue_export_download_link(@e, @l, @ttl)", Db.Uuid("e", exportId), Db.Uuid("l", linkId), Db.P("ttl", ttlSeconds));
        return expires is { } value ? Utc(value) : null;
    }

    /// <summary>Consome o link (uso único): devolve a referência do arquivo ou <c>null</c>.</summary>
    public static Task<string?> ConsumeDownloadLinkAsync(DbTx tx, Guid exportId, Guid linkId) =>
        tx.ScalarAsync<string>("SELECT nina.consume_export_download_link(@e, @l)", Db.Uuid("e", exportId), Db.Uuid("l", linkId));

    // ---------------------------------------------------------------- exclusão de conta

    public static Task<DeletionRow?> GetLatestDeletionAsync(DbTx tx, Guid userId) =>
        tx.QueryFirstAsync(DeletionSelect + " WHERE r.user_id = @u ORDER BY r.requested_at DESC LIMIT 1", ReadDeletion, Db.Uuid("u", userId));

    public static Task<DeletionRow?> GetDeletionAsync(DbTx tx, Guid userId, Guid id) =>
        tx.QueryFirstAsync(DeletionSelect + " WHERE r.user_id = @u AND r.id = @id", ReadDeletion, Db.Uuid("u", userId), Db.Uuid("id", id));

    public static async Task<bool> HasOpenDeletionAsync(DbTx tx, Guid userId) =>
        await tx.ScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM nina.account_deletion_request WHERE user_id = @u AND status IN ('SCHEDULED', 'BLOCKED'))", Db.Uuid("u", userId));

    public static async Task<string> DeletionPolicyAsync(DbTx tx) =>
        await tx.ScalarAsync<string>("SELECT nina.param_text('privacy.owner_deletion_policy', 'CASCADE')") ?? "CASCADE";

    public static async Task<Guid> RequestDeletionAsync(DbTx tx, byte[] jtiHash) =>
        await tx.ScalarAsync<Guid>("SELECT nina.request_account_deletion(@h)", Db.Bytes("h", jtiHash));

    /// <summary>Cancela o pedido aberto do usuário (o gatilho do banco recusa depois de <c>scheduled_for</c>: NN011). Devolve o id ou <c>null</c> se não há pedido aberto.</summary>
    public static Task<Guid?> CancelOpenDeletionAsync(DbTx tx, Guid userId) =>
        tx.ScalarAsync<Guid?>(
            "UPDATE nina.account_deletion_request SET status = 'CANCELLED' WHERE user_id = @u AND status IN ('SCHEDULED', 'BLOCKED') RETURNING id",
            Db.Uuid("u", userId));

    /// <summary>Encerra as sessões do usuário ao agendar a exclusão (contrato: "Encerra todas as sessões"); o login volta a existir para cancelar.</summary>
    public static Task<int> RevokeAllSessionsAsync(DbTx tx, Guid userId) =>
        tx.ExecAsync(
            "UPDATE nina.auth_session SET revoked_at = now(), revoked_reason = 'ACCOUNT_DELETED' WHERE user_id = @u AND revoked_at IS NULL",
            Db.Uuid("u", userId));

    // ---------------------------------------------------------------- requisições de privacidade

    public static Task<List<PrivacyRow>> ListPrivacyRequestsAsync(DbTx tx, Guid userId, int take, DateTimeOffset? beforeAt, Guid? beforeId) =>
        tx.QueryAsync(
            PrivacySelect + """
             WHERE p.user_id = @u AND (@at::timestamptz IS NULL OR (p.requested_at, p.id) < (@at::timestamptz, @id::uuid))
             ORDER BY p.requested_at DESC, p.id DESC LIMIT @take
            """,
            ReadPrivacy, Db.Uuid("u", userId), Db.Timestamp("at", beforeAt), Db.Uuid("id", beforeId), Db.P("take", take));

    public static Task<PrivacyRow?> GetPrivacyRequestAsync(DbTx tx, Guid userId, Guid id) =>
        tx.QueryFirstAsync(PrivacySelect + " WHERE p.user_id = @u AND p.id = @id", ReadPrivacy, Db.Uuid("u", userId), Db.Uuid("id", id));

    public static async Task<bool> HasOpenPrivacyRequestAsync(DbTx tx, Guid userId, string type) =>
        await tx.ScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM nina.privacy_request WHERE user_id = @u AND request_type = @t
                            AND status IN ('REQUESTED', 'SCHEDULED', 'IN_PROGRESS'))
            """,
            Db.Uuid("u", userId), Db.Text("t", type));

    public static async Task<Guid> OpenPrivacyRequestAsync(DbTx tx, string type, byte[] jtiHash, string? note) =>
        await tx.ScalarAsync<Guid>(
            "SELECT nina.open_privacy_request(@t, 'REAUTHENTICATION', @h, @n)", Db.Text("t", type), Db.Bytes("h", jtiHash), Db.Text("n", note));

    public static Task CancelPrivacyRequestAsync(DbTx tx, Guid id) =>
        tx.ExecAsync("SELECT nina.cancel_privacy_request(@id)", Db.Uuid("id", id));

    // ---------------------------------------------------------------- auditoria

    public static Task<List<AuditRow>> MyAuditEventsAsync(DbTx tx, int take, long? before) =>
        tx.QueryAsync(
            "SELECT id, occurred_at, NULL::uuid, NULL::text, action, entity_type, entity_id, metadata_safe::text FROM nina.my_audit_events(@take, @before)",
            ReadAudit, Db.P("take", take), Db.P("before", before, NpgsqlDbType.Bigint));

    public static Task<List<AuditRow>> BabyAuditEventsAsync(DbTx tx, Guid babyId, int take, long? before) =>
        tx.QueryAsync(
            "SELECT id, occurred_at, actor_user_id, actor_display_name, action, entity_type, entity_id, metadata_safe::text FROM nina.baby_audit_events(@b, @take, @before)",
            ReadAudit, Db.Uuid("b", babyId), Db.P("take", take), Db.P("before", before, NpgsqlDbType.Bigint));

    // ---------------------------------------------------------------- mapeamento

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static ExportRow ReadExport(Npgsql.NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2),
        r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4),
        r.GetInt32(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7));

    private static DeletionRow ReadDeletion(Npgsql.NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2), r.GetInt32(3), r.GetFieldValue<DateTimeOffset>(4),
        r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.IsDBNull(6) ? null : r.GetString(6));

    private static PrivacyRow ReadPrivacy(Npgsql.NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3), r.GetFieldValue<DateTimeOffset>(4),
        r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6),
        r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetGuid(8), r.GetBoolean(9));

    private static AuditRow ReadAudit(Npgsql.NpgsqlDataReader r) => new(
        r.GetInt64(0), r.GetFieldValue<DateTimeOffset>(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(3) ? null : r.GetString(3),
        r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetGuid(6), r.GetString(7));
}
