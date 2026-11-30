using Nina.SharedKernel.Audit;
using Nina.SharedKernel.Data;
using Nina.Subscriptions.Contracts;
using Nina.Subscriptions.Persistence;

namespace Nina.Subscriptions.Services;

/// <summary>Leitura do entitlement do chamador (<c>GET /me/entitlements</c>); reivindica antes o assento pendente por e-mail verificado.</summary>
public sealed class EntitlementReader(SubscriptionsDb db, AuditLog audit, EntitlementBuilder builder)
{
    public Task<EntitlementDto> GetAsync(Guid userId, CancellationToken ct) =>
        db.RunAsync(userId, async tx =>
        {
            if (await SubscriptionStore.ClaimSeatAsync(tx) is { } familyId)
            {
                await audit.AppendAsync(tx, new AuditEntry("entitlement.seat_claimed", userId, "FAMILY_SEAT", familyId));
            }

            return await builder.BuildAsync(tx);
        }, ct);
}

/// <summary>
/// Pergunta pública dos demais módulos: "esta pessoa/família/bebê tem o recurso?" (ADR-0005, RB-009). Sempre avaliada no banco com o
/// contexto de <paramref name="actingUserId"/> (a RLS e as funções definer só respondem "sim" a quem integra a família). Recurso
/// desconhecido ou desligado = <c>false</c> (bloqueado por padrão).
/// </summary>
public interface IEntitlementService
{
    /// <summary>O usuário tem o recurso pelo melhor plano vigente (próprio ou compartilhado)?</summary>
    Task<bool> UserHasFeatureAsync(Guid userId, string featureKey, CancellationToken cancellationToken);

    /// <summary>A família tem o recurso? Só responde "sim" ao titular ou a membro vivo do entitlement dela.</summary>
    Task<bool> FamilyHasFeatureAsync(Guid actingUserId, Guid familyId, string featureKey, CancellationToken cancellationToken);

    /// <summary>A família do bebê tem o recurso? Exige vínculo ativo do usuário com o bebê (senão <c>false</c>).</summary>
    Task<bool> BabyHasFeatureAsync(Guid actingUserId, Guid babyId, string featureKey, CancellationToken cancellationToken);

    /// <summary>Variante dentro de uma transação já aberta (contexto de RLS do usuário já definido).</summary>
    Task<bool> UserHasFeatureAsync(DbTx tx, string featureKey);

    Task<bool> BabyHasFeatureAsync(DbTx tx, Guid babyId, string featureKey);
}

internal sealed class EntitlementService(NinaDb db) : IEntitlementService
{
    private const int MaxKeyLength = 100;

    public Task<bool> UserHasFeatureAsync(Guid userId, string featureKey, CancellationToken cancellationToken) =>
        Ask(userId, featureKey, tx => SubscriptionStore.UserHasFeatureAsync(tx, featureKey), cancellationToken);

    public Task<bool> FamilyHasFeatureAsync(Guid actingUserId, Guid familyId, string featureKey, CancellationToken cancellationToken) =>
        Ask(actingUserId, featureKey, tx => SubscriptionStore.FamilyHasFeatureAsync(tx, familyId, featureKey), cancellationToken);

    public Task<bool> BabyHasFeatureAsync(Guid actingUserId, Guid babyId, string featureKey, CancellationToken cancellationToken) =>
        Ask(actingUserId, featureKey, tx => SubscriptionStore.BabyHasFeatureAsync(tx, babyId, featureKey), cancellationToken);

    public Task<bool> UserHasFeatureAsync(DbTx tx, string featureKey) =>
        Valid(featureKey) ? SubscriptionStore.UserHasFeatureAsync(tx, featureKey) : Task.FromResult(false);

    public Task<bool> BabyHasFeatureAsync(DbTx tx, Guid babyId, string featureKey) =>
        Valid(featureKey) ? SubscriptionStore.BabyHasFeatureAsync(tx, babyId, featureKey) : Task.FromResult(false);

    private Task<bool> Ask(Guid userId, string featureKey, Func<DbTx, Task<bool>> query, CancellationToken ct) =>
        Valid(featureKey) ? db.InTransactionAsync(userId, query, ct) : Task.FromResult(false);

    private static bool Valid(string featureKey) => !string.IsNullOrWhiteSpace(featureKey) && featureKey.Length <= MaxKeyLength;
}
