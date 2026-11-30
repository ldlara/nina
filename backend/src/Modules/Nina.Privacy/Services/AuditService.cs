using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Nina.Privacy.Contracts;
using Nina.Privacy.Persistence;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Services;

/// <summary>
/// Auditoria somente leitura (RF-055, SEC-030): a trilha da própria conta e a atividade de acesso de um bebê (só o Owner). O banco já devolve só
/// o que o catálogo <c>nina.audit_action</c> declara (<c>allowed_keys</c>) e nunca <c>ip_hash</c>, <c>request_id</c> nem <c>jti</c>; aqui não se acrescenta nada.
/// O <c>id</c> do contrato é UUID: derivado por HMAC do id interno (estável, sem expor o contador global do banco).
/// </summary>
public sealed class AuditService(PrivacyDb db, PrivacyRateGate gate, PageTokens pages, SecretKeys keys)
{
    private const string MineKind = "audit-mine";
    private const string BabyKind = "audit-baby";
    private readonly byte[] _idKey = keys.Derive("audit-event-id");

    public async Task<AuditEventPageDto> ListMineAsync(Guid userId, int? limit, string? pageToken, CancellationToken ct)
    {
        gate.General(userId);
        var take = PageTokens.ParseLimit(limit);
        var cursor = pages.Open(pageToken, MineKind, userId, Guid.Empty);
        var rows = await db.RunAsync(userId, tx => PrivacyStore.MyAuditEventsAsync(tx, take + 1, cursor?.Number), ct);
        return ToPage(rows, take, MineKind, userId, Guid.Empty);
    }

    /// <summary>Atividade de acesso do bebê. Sem vínculo: 404 uniforme; vínculo revogado: 403 <c>ACCESS_REVOKED</c>; vínculo ativo que não é Owner: 403 <c>FORBIDDEN_ROLE</c>.</summary>
    public async Task<AuditEventPageDto> ListBabyAsync(Guid userId, Guid babyId, int? limit, string? pageToken, CancellationToken ct)
    {
        gate.General(userId);
        var take = PageTokens.ParseLimit(limit);
        var cursor = pages.Open(pageToken, BabyKind, userId, babyId);
        var rows = await db.RunAsync(userId, async tx =>
        {
            var access = await PrivacyStore.GetBabyAccessAsync(tx, userId, babyId);
            if (access.Role is null)
            {
                throw access.Revoked ? ProblemException.Forbidden("ACCESS_REVOKED", "Access revoked") : ProblemException.NotFound();
            }

            return access.Role == "OWNER"
                ? await PrivacyStore.BabyAuditEventsAsync(tx, babyId, take + 1, cursor?.Number)
                : throw ProblemException.Forbidden("FORBIDDEN_ROLE", "Role not allowed");
        }, ct);
        return ToPage(rows, take, BabyKind, userId, babyId);
    }

    private AuditEventPageDto ToPage(List<AuditRow> rows, int take, string kind, Guid owner, Guid scope)
    {
        var page = rows.Take(take).ToList();
        var next = rows.Count > take ? pages.Seal(new PageTokens.Cursor(kind, owner, scope, page[^1].Id, Guid.Empty)) : null;
        return new AuditEventPageDto([.. page.Select(ToDto)], new PageInfoDto(next is not null, next));
    }

    private AuditEventDto ToDto(AuditRow r)
    {
        var actor = r.ActorId is { } id && r.ActorName is { Length: > 0 } name ? new UserRefDto(id, name) : null;
        return new AuditEventDto(
            EventId(r.Id), actor, r.Action, r.EntityType, r.EntityId, r.OccurredAt,
            JsonNode.Parse(r.MetadataJson) as JsonObject ?? new JsonObject());
    }

    private Guid EventId(long id) => new(HMACSHA256.HashData(_idKey, Encoding.ASCII.GetBytes(id.ToString(System.Globalization.CultureInfo.InvariantCulture)))[..16]);
}
