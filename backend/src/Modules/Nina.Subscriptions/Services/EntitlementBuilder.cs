using Microsoft.Extensions.Options;
using Nina.SharedKernel.Data;
using Nina.Subscriptions.Contracts;
using Nina.Subscriptions.Persistence;

namespace Nina.Subscriptions.Services;

/// <summary>
/// Monta o <c>Entitlement</c> do contrato a partir do estado do banco (RB-009): plano, estado, origem (próprio/compartilhado), flags e assentos.
/// Nada vem do cliente. O cache offline (D-31) nunca passa do fim da assinatura.
/// </summary>
public sealed class EntitlementBuilder(TimeProvider time, IOptions<SubscriptionsOptions> options)
{
    private const string FreePlan = "free";

    public async Task<EntitlementDto> BuildAsync(DbTx tx, bool pending = false)
    {
        var now = time.GetUtcNow();
        var row = await SubscriptionStore.GetEntitlementAsync(tx);
        var features = await SubscriptionStore.GetFeaturesAsync(tx);
        var premium = row is not null && row.PlanCode != FreePlan;
        var seats = premium && row!.MemberRole == "HOLDER" ? await SubscriptionStore.GetSeatsAsync(tx) : null;
        var status = pending && !premium ? "PENDING" : StatusOf(row, now);
        var cache = now.AddHours(Math.Max(1, options.Value.CacheTtlHours));
        if (premium && row!.ValidUntil is { } until && until < cache)
        {
            cache = until;
        }

        return new EntitlementDto(
            premium ? "PREMIUM" : "FREE",
            status,
            row is null ? "NONE" : row.MemberRole == "ADDITIONAL" ? "SHARED" : "OWN",
            row?.OwnerDisplayName,
            row?.Store,
            row?.ValidUntil,
            premium ? row!.AutoRenews : null,
            now,
            cache,
            [.. features.Select(f => ToFeature(f, premium))],
            seats is null ? null : ToSeats(seats));
    }

    private static string StatusOf(EntitlementRow? row, DateTimeOffset now)
    {
        if (row is null)
        {
            return "NONE";
        }

        // O acesso dura até o fim da carência: depois do vencimento da loja e antes do fim do acesso o estado é GRACE.
        return row.Status == "ACTIVE" && row.SubscriptionValidUntil is { } expiry && expiry <= now ? "GRACE" : row.Status;
    }

    private static FeatureDto ToFeature(FeatureRow f, bool premium) =>
        f.Enabled
            ? new FeatureDto(f.Key, true, f.Limit, null)
            : new FeatureDto(f.Key, false, null, f.FlagStatus == "DISABLED" ? "FLAG_OFF" : premium ? "PLAN_LIMIT" : "PREMIUM_REQUIRED");

    private static SeatsDto ToSeats(SeatRow seats)
    {
        AdditionalSeatDto? additional = seats.AdditionalUser is not null
            ? new AdditionalSeatDto(seats.AdditionalMembership, seats.EmailMasked, "ACTIVE", seats.IsCaregiver ?? false)
            : seats.Status == "PENDING" ? new AdditionalSeatDto(null, seats.EmailMasked, "PENDING", false) : null;
        return new SeatsDto(seats.Total, seats.Used, additional);
    }
}
