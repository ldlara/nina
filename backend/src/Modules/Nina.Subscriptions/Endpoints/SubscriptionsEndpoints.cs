using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Nina.Family.Services;
using Nina.SharedKernel.Security;
using Nina.Subscriptions.Contracts;
using Nina.Subscriptions.Services;

namespace Nina.Subscriptions.Endpoints;

/// <summary>
/// Endpoints do módulo Subscriptions conforme <c>contracts/openapi.yaml</c> v1.0.1 (prefixo <c>/v1</c>; a API interna só é alcançada pelo BFF):
/// <c>getEntitlements</c>, <c>submitPurchase</c>, <c>restorePurchases</c>, <c>assignFamilySeat</c> e <c>releaseFamilySeat</c>.
/// </summary>
public static class SubscriptionsEndpoints
{
    public static IEndpointRouteBuilder MapSubscriptionsEndpoints(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/v1").RequireAuthorization().WithTags("Subscriptions");

        v1.MapGet("/me/entitlements", async (ClaimsPrincipal user, EntitlementReader reader, SubscriptionsRateGate gate, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            gate.General(userId);
            return TypedResults.Json(await reader.GetAsync(userId, ct));
        });

        v1.MapPost("/subscriptions/purchases", async (
            [FromBody] PurchaseRequest body, HttpContext http, ClaimsPrincipal user, PurchaseService purchases,
            IdempotencyStore idempotency, SubscriptionsRateGate gate, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            gate.General(userId);
            gate.StoreCall(userId);
            return await idempotency.ExecuteAsync(
                http, userId, "subscription.purchase", IdempotencyStore.Fingerprint("subscription.purchase", body),
                async () =>
                {
                    var (status, entitlement) = await purchases.SubmitAsync(userId, body, ct);
                    return (status, entitlement);
                });
        });

        v1.MapPost("/subscriptions/restore", async (
            [FromBody] RestoreRequest body, ClaimsPrincipal user, PurchaseService purchases, SubscriptionsRateGate gate, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            gate.General(userId);
            gate.StoreCall(userId);
            return TypedResults.Json(await purchases.RestoreAsync(userId, body, ct));
        });

        v1.MapPut("/subscriptions/family-seat", async (
            [FromBody] FamilySeatRequest body, ClaimsPrincipal user, SeatService seats, SubscriptionsRateGate gate, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            gate.General(userId);
            gate.SeatChange(userId);
            return TypedResults.Json(await seats.AssignAsync(userId, body, ct));
        });

        v1.MapDelete("/subscriptions/family-seat", async (ClaimsPrincipal user, SeatService seats, SubscriptionsRateGate gate, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            gate.General(userId);
            gate.SeatChange(userId);
            await seats.ReleaseAsync(userId, ct);
            return Results.NoContent();
        });

        return app;
    }
}
