using Microsoft.Extensions.Options;
using Nina.SharedKernel.Data;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;
using Npgsql;

namespace Nina.Subscriptions.Services;

/// <summary>Tradução dos erros de negócio do banco (SQLSTATE <c>NN02x</c>, migração 0001 seção 7) para RFC 7807, sem repassar o texto do banco.</summary>
internal static class SubscriptionErrors
{
    public const string PurchaseConflict = "PURCHASE_CONFLICT";

    public static ProblemException PurchaseRejected() =>
        ProblemException.Conflict(PurchaseConflict, "The purchase could not be validated or belongs to another account");

    public static ProblemException? Map(PostgresException ex) => ex.SqlState switch
    {
        "NN022" => PurchaseRejected(),
        "NN023" => ProblemException.Conflict("NO_ACTIVE_SUBSCRIPTION", "There is no active premium subscription"),
        "NN024" => ProblemException.Forbidden("FORBIDDEN_ROLE", "Only the plan holder can manage the seat"),
        "NN025" => ProblemException.NotFound(),
        "NN026" => ProblemException.Conflict("ALREADY_PLAN_HOLDER", "The person already holds a premium plan"),
        "NN021" => ProblemException.Conflict("SEAT_TAKEN", "The additional seat is already taken"),
        "22023" => ProblemException.Validation(new FieldError("body", "INVALID_BODY")),
        PostgresErrorCodes.UniqueViolation when ex.ConstraintName is { } c && (c.StartsWith("subscription_", StringComparison.Ordinal) || c.StartsWith("family_entitlement_", StringComparison.Ordinal)) =>
            PurchaseRejected(),
        _ => null,
    };
}

/// <summary>Executa o trabalho numa transação com contexto de RLS (<c>nina.user_id</c>) e converte erros de negócio do banco em <see cref="ProblemException"/>.</summary>
public sealed class SubscriptionsDb(NinaDb db)
{
    public async Task<T> RunAsync<T>(Guid userId, Func<DbTx, Task<T>> work, CancellationToken cancellationToken)
    {
        try
        {
            return await db.InTransactionAsync(userId, work, cancellationToken);
        }
        catch (PostgresException ex) when (SubscriptionErrors.Map(ex) is { } problem)
        {
            throw problem;
        }
    }
}

/// <summary>Limites de taxa do módulo (SEC-040), por usuário; excesso gera <c>429</c> + <c>Retry-After</c>.</summary>
public sealed class SubscriptionsRateGate(IRateLimiter limiter, IOptions<SubscriptionsOptions> options)
{
    private SubscriptionsRateLimits Limits => options.Value.RateLimits;

    public void General(Guid userId) =>
        Enforce($"subs:any:{userId:N}", Limits.RequestsPerUserPerMinute, TimeSpan.FromMinutes(1));

    public void StoreCall(Guid userId) =>
        Enforce($"subs:store:{userId:N}", Limits.StoreCallsPerUserPerHour, TimeSpan.FromHours(1));

    public void SeatChange(Guid userId) =>
        Enforce($"subs:seat:{userId:N}", Limits.SeatChangesPerUserPerHour, TimeSpan.FromHours(1));

    private void Enforce(string key, int limit, TimeSpan window)
    {
        var decision = limiter.Consume(key, limit, window);
        if (!decision.Allowed)
        {
            throw ProblemException.RateLimited(Math.Max(1, decision.RetryAfterSeconds));
        }
    }
}
