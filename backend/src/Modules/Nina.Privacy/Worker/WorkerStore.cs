using Nina.SharedKernel.Data;
using NpgsqlTypes;

namespace Nina.Privacy.Worker;

public sealed record PendingExport(Guid Id, Guid UserId, Guid[] BabyIds);

public sealed record DueDeletion(Guid UserId);

public sealed record DuePrivacyRequest(Guid Id, Guid UserId);

public sealed record PrivacyRequestClosing(Guid Id, string Status, string? Reason);

/// <summary>SQL do worker (papel <c>nina_worker</c>): só o que o papel pode (SELECT amplo; UPDATE em <c>data_export_request</c> e <c>outbox_message</c>; funções definer de exclusão).</summary>
public static class WorkerStore
{
    /// <summary>Pedidos de exportação ainda não atendidos (o mais antigo primeiro); trava as linhas para não duplicar entre instâncias.</summary>
    public static Task<List<Guid>> PendingExportIdsAsync(DbTx tx, int take) =>
        tx.QueryAsync(
            "SELECT id FROM nina.data_export_request WHERE status = 'REQUESTED' ORDER BY requested_at, id LIMIT @take",
            r => r.GetGuid(0), Db.P("take", take));

    /// <summary>Reabre exportações presas em PROCESSING (worker que caiu no meio): volta a REQUESTED depois de 6 h.</summary>
    public static Task<int> ReopenStuckExportsAsync(DbTx tx) =>
        tx.ExecAsync("UPDATE nina.data_export_request SET status = 'REQUESTED' WHERE status = 'PROCESSING' AND requested_at < now() - interval '6 hours'");

    /// <summary>Reivindica o pedido (REQUESTED -> PROCESSING) de forma atômica; <c>null</c> se outra instância já o pegou.</summary>
    public static Task<PendingExport?> ClaimExportAsync(DbTx tx, Guid exportId) =>
        tx.QueryFirstAsync(
            "UPDATE nina.data_export_request SET status = 'PROCESSING' WHERE id = @id AND status = 'REQUESTED' RETURNING id, user_id, baby_ids",
            r => new PendingExport(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<Guid[]>(2)), Db.Uuid("id", exportId));

    /// <summary>Marca pronto. <c>false</c> = o pedido deixou de estar em PROCESSING (ex.: <c>erase_baby</c> o invalidou): o arquivo deve ser apagado.</summary>
    public static async Task<bool> CompleteExportAsync(DbTx tx, Guid exportId, string fileRef, int retentionDays) =>
        await tx.ExecAsync(
            """
            UPDATE nina.data_export_request
               SET status = 'READY', file_ref = @ref, completed_at = now(), expires_at = now() + make_interval(days => @days)
             WHERE id = @id AND status = 'PROCESSING'
            """,
            Db.Uuid("id", exportId), Db.Text("ref", fileRef), Db.P("days", retentionDays)) == 1;

    public static Task<int> FailExportAsync(DbTx tx, Guid exportId) =>
        tx.ExecAsync(
            "UPDATE nina.data_export_request SET status = 'FAILED', completed_at = now(), file_ref = NULL WHERE id = @id AND status IN ('REQUESTED', 'PROCESSING')",
            Db.Uuid("id", exportId));

    /// <summary>Arquivos prontos já vencidos: viram EXPIRED (sem <c>file_ref</c>). Devolve os ids para apagar o arquivo.</summary>
    public static Task<List<Guid>> ExpireReadyExportsAsync(DbTx tx, int take) =>
        tx.QueryAsync(
            """
            UPDATE nina.data_export_request SET status = 'EXPIRED', file_ref = NULL
             WHERE id IN (SELECT id FROM nina.data_export_request WHERE status = 'READY' AND expires_at <= now() ORDER BY expires_at LIMIT @take)
            RETURNING id
            """,
            r => r.GetGuid(0), Db.P("take", take));

    /// <summary>Exportações do usuário com arquivo (para apagar antes de a conta ser anonimizada, que zera <c>file_ref</c>).</summary>
    public static Task<List<Guid>> ExportsWithFileAsync(DbTx tx, Guid userId) =>
        tx.QueryAsync(
            "SELECT id FROM nina.data_export_request WHERE user_id = @u AND file_ref IS NOT NULL", r => r.GetGuid(0), Db.Uuid("u", userId));

    // ---------------------------------------------------------------- outbox: ExportFileInvalidated (apagar o arquivo)

    public static Task<List<(long Id, Guid ExportId)>> PendingInvalidationsAsync(DbTx tx, int take) =>
        tx.QueryAsync(
            """
            SELECT id, aggregate_id FROM nina.outbox_message
             WHERE event_type = 'ExportFileInvalidated' AND aggregate_id IS NOT NULL AND processed_at IS NULL AND dead_lettered_at IS NULL AND available_at <= now()
             ORDER BY id LIMIT @take
            """,
            r => (r.GetInt64(0), r.GetGuid(1)), Db.P("take", take));

    public static Task<int> MarkOutboxProcessedAsync(DbTx tx, long id) =>
        tx.ExecAsync("UPDATE nina.outbox_message SET processed_at = now() WHERE id = @id", Db.P("id", id, NpgsqlDbType.Bigint));

    // ---------------------------------------------------------------- exclusão de conta e anonimização

    /// <summary>Pedidos de exclusão cuja janela de arrependimento já terminou (o banco só executa depois de <c>scheduled_for</c>).</summary>
    public static Task<List<DueDeletion>> DueDeletionsAsync(DbTx tx, int take) =>
        tx.QueryAsync(
            "SELECT user_id FROM nina.account_deletion_request WHERE status = 'SCHEDULED' AND scheduled_for <= now() ORDER BY scheduled_for, id LIMIT @take",
            r => new DueDeletion(r.GetGuid(0)), Db.P("take", take));

    public static Task EraseUserAsync(DbTx tx, Guid userId) =>
        tx.ExecAsync("SELECT nina.erase_user(@u, NULL)", Db.Uuid("u", userId));

    public static Task<List<DuePrivacyRequest>> DueAnonymizationsAsync(DbTx tx, int take) =>
        tx.QueryAsync(
            """
            SELECT id, user_id FROM nina.privacy_request
             WHERE request_type = 'ANONYMIZATION' AND status IN ('REQUESTED', 'SCHEDULED', 'IN_PROGRESS') AND scheduled_for <= now()
             ORDER BY scheduled_for, id LIMIT @take
            """,
            r => new DuePrivacyRequest(r.GetGuid(0), r.GetGuid(1)), Db.P("take", take));

    public static Task FulfillAnonymizationAsync(DbTx tx, Guid requestId) =>
        tx.ExecAsync("SELECT nina.fulfill_privacy_erasure(@id, NULL)", Db.Uuid("id", requestId));

    // ---------------------------------------------------------------- ACCESS/EXPORT: encerramento conforme o arquivo

    public static Task<List<PrivacyRequestClosing>> ExportRequestsToCloseAsync(DbTx tx, int take) =>
        tx.QueryAsync(
            """
            SELECT p.id, CASE e.status WHEN 'READY' THEN 'COMPLETED' ELSE 'REJECTED' END,
                   CASE e.status WHEN 'READY' THEN NULL WHEN 'FAILED' THEN 'EXPORT_FAILED' ELSE 'EXPORT_EXPIRED' END
              FROM nina.privacy_request p JOIN nina.data_export_request e ON e.privacy_request_id = p.id
             WHERE p.request_type IN ('ACCESS', 'EXPORT') AND p.status IN ('REQUESTED', 'IN_PROGRESS') AND e.status IN ('READY', 'FAILED', 'EXPIRED')
             ORDER BY p.requested_at LIMIT @take
            """,
            r => new PrivacyRequestClosing(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)), Db.P("take", take));

    public static Task ClosePrivacyRequestAsync(DbTx tx, PrivacyRequestClosing closing) =>
        tx.ExecAsync("SELECT nina.close_privacy_request(@id, @status, @reason, NULL)", Db.Uuid("id", closing.Id), Db.Text("status", closing.Status), Db.Text("reason", closing.Reason));
}
