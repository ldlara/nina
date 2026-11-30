using Nina.SharedKernel.Audit;
using Nina.SharedKernel.Http;
using Nina.Subscriptions.Contracts;
using Nina.Subscriptions.Persistence;

namespace Nina.Subscriptions.Services;

/// <summary>
/// Assento premium adicional (RF-043, ADR-0005/0009). Regras de papel e limite vivem no banco (<c>assign_family_seat</c>): só o titular do
/// plano atribui; o alvo é um cuidador ativo de bebê do Owner ou um e-mail (o adicional NÃO precisa ser cuidador); quem já é titular não
/// vira assento; no máximo um adicional. Revogar/remover cuidador não libera o assento; só <c>DELETE</c> ou o fim da assinatura.
/// </summary>
public sealed class SeatService(SubscriptionsDb db, AuditLog audit, EntitlementBuilder builder)
{
    public Task<EntitlementDto> AssignAsync(Guid userId, FamilySeatRequest request, CancellationToken ct)
    {
        var email = Validate(request);
        return db.RunAsync(userId, async tx =>
        {
            var outcome = await SubscriptionStore.AssignSeatAsync(tx, request.MembershipId, email);
            await audit.AppendAsync(tx, new AuditEntry(
                "entitlement.seat_assigned", userId, "FAMILY_SEAT",
                Metadata: new Dictionary<string, object?> { ["pending"] = outcome == "PENDING" }));
            return await builder.BuildAsync(tx);
        }, ct);
    }

    public Task ReleaseAsync(Guid userId, CancellationToken ct) =>
        db.RunAsync(userId, async tx =>
        {
            if (!await SubscriptionStore.ReleaseSeatAsync(tx))
            {
                throw ProblemException.NotFound();
            }

            await audit.AppendAsync(tx, new AuditEntry("entitlement.seat_released", userId, "FAMILY_SEAT"));
            return true;
        }, ct);

    private static string? Validate(FamilySeatRequest request)
    {
        if ((request.MembershipId is null) == (request.Email is null))
        {
            throw ProblemException.Validation(new FieldError(request.MembershipId is null ? "membership_id" : "email", "EXACTLY_ONE_REQUIRED"));
        }

        if (request.Email is null)
        {
            return null;
        }

        var email = request.Email.Trim().ToLowerInvariant();
        return IsValidEmailShape(email) && email.Length <= 254 ? email : throw ProblemException.Validation(new FieldError("email", "INVALID_FORMAT"));
    }

    // Validação linear (sem regex) para evitar DoS por backtracking.
    private static bool IsValidEmailShape(string value)
    {
        var at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@') || at == value.Length - 1 || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var labels = value[(at + 1)..].Split('.');
        return labels.Length >= 2 && labels.All(l => l.Length > 0);
    }
}
