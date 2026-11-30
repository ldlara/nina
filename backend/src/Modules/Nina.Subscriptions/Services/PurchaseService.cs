using Microsoft.Extensions.Options;
using Nina.SharedKernel.Audit;
using Nina.SharedKernel.Http;
using Nina.Subscriptions.Contracts;
using Nina.Subscriptions.Persistence;
using Nina.Subscriptions.Receipts;

namespace Nina.Subscriptions.Services;

/// <summary>
/// Compra e restauração (RF-041/042): o recibo é validado junto à loja; estado e expiração são calculados no servidor (INV-25) e só então
/// gravados pela função <c>nina.apply_subscription_receipt</c>. Idempotente por <c>(loja, transação original)</c> (INV-26); recibo de outra
/// conta/família, adulterado, de produto desconhecido ou que não confere com o pedido: <c>409 PURCHASE_CONFLICT</c> sem conceder nada.
/// </summary>
public sealed class PurchaseService(
    SubscriptionsDb db,
    IAppleReceiptVerifier apple,
    IGoogleReceiptVerifier google,
    IOptions<SubscriptionsOptions> options,
    TimeProvider time,
    AuditLog audit,
    EntitlementBuilder builder)
{
    private const int MaxRestoreItems = 50;

    public async Task<(int Status, EntitlementDto Body)> SubmitAsync(Guid userId, PurchaseRequest request, CancellationToken ct)
    {
        var (store, credential) = ValidatePurchase(request);
        var receipt = await VerifyAsync(userId, store, credential, ct);
        await EnsureAcceptableAsync(userId, receipt, request.ProductId!, ct);
        if (receipt.State == StoreState.Pending)
        {
            return (StatusCodes.Status202Accepted, await db.RunAsync(userId, tx => builder.BuildAsync(tx, pending: true), ct));
        }

        var body = await ApplyAsync(userId, [receipt], restore: false, ct);
        return (StatusCodes.Status200OK, body);
    }

    public async Task<EntitlementDto> RestoreAsync(Guid userId, RestoreRequest request, CancellationToken ct)
    {
        var (store, credentials) = ValidateRestore(request);
        var receipts = new List<StoreReceipt>();
        foreach (var credential in credentials)
        {
            var receipt = await VerifyAsync(userId, store, credential, ct);
            await EnsureAcceptableAsync(userId, receipt, receipt.ProductId, ct);
            if (receipt.State != StoreState.Pending)
            {
                receipts.Add(receipt);
            }
        }

        return await ApplyAsync(userId, receipts, restore: true, ct);
    }

    private async Task<EntitlementDto> ApplyAsync(Guid userId, List<StoreReceipt> receipts, bool restore, CancellationToken ct)
    {
        try
        {
            return await db.RunAsync(userId, async tx =>
            {
                foreach (var receipt in receipts)
                {
                    var evaluated = ReceiptEvaluator.Evaluate(receipt, time.GetUtcNow());
                    var applied = await SubscriptionStore.ApplyReceiptAsync(tx, receipt, evaluated, PlanFor(receipt.ProductId)!);
                    if (!restore)
                    {
                        await audit.AppendAsync(tx, new AuditEntry(
                            "subscription.validated", userId, "SUBSCRIPTION", applied.SubscriptionId,
                            Metadata: new Dictionary<string, object?> { ["store"] = receipt.Store, ["outcome"] = applied.Outcome, ["status"] = evaluated.Status }));
                    }
                }

                if (restore)
                {
                    await audit.AppendAsync(tx, new AuditEntry(
                        "subscription.restored", userId, "SUBSCRIPTION",
                        Metadata: new Dictionary<string, object?> { ["store"] = receipts.FirstOrDefault()?.Store ?? "NONE", ["count"] = receipts.Count }));
                }

                return await builder.BuildAsync(tx);
            }, ct);
        }
        catch (ProblemException ex) when (ex.Code == SubscriptionErrors.PurchaseConflict)
        {
            await RecordRejectionAsync(userId, receipts.FirstOrDefault()?.Store ?? "NONE", "OTHER_ACCOUNT", ct);
            throw;
        }
    }

    private async Task<StoreReceipt> VerifyAsync(Guid userId, string store, string credential, CancellationToken ct)
    {
        try
        {
            return store == "APPLE" ? await apple.VerifyAsync(credential, ct) : await google.VerifyAsync(credential, ct);
        }
        catch (ReceiptInvalidException)
        {
            await RecordRejectionAsync(userId, store, "INVALID_RECEIPT", ct);
            throw SubscriptionErrors.PurchaseRejected();
        }
        catch (StoreUnavailableException)
        {
            // Falha fechada: sem confirmação da loja nada é concedido.
            throw new ProblemException(StatusCodes.Status503ServiceUnavailable, "STORE_UNAVAILABLE", "The store could not be reached") { RetryAfterSeconds = 30 };
        }
    }

    private async Task EnsureAcceptableAsync(Guid userId, StoreReceipt receipt, string requestedProduct, CancellationToken ct)
    {
        var reason = receipt.ProductId != requestedProduct ? "PRODUCT_MISMATCH"
            : PlanFor(receipt.ProductId) is null ? "UNKNOWN_PRODUCT"
            : BindingRejected(userId, receipt) ? "OTHER_ACCOUNT"
            : null;
        if (reason is not null)
        {
            await RecordRejectionAsync(userId, receipt.Store, reason, ct);
            throw SubscriptionErrors.PurchaseRejected();
        }
    }

    private bool BindingRejected(Guid userId, StoreReceipt receipt) =>
        receipt.AccountBinding is { } bound ? bound != userId : options.Value.RequireAccountBinding;

    private string? PlanFor(string productId) =>
        options.Value.ProductPlans.TryGetValue(productId, out var plan) ? plan : null;

    private Task<bool> RecordRejectionAsync(Guid userId, string store, string reason, CancellationToken ct) =>
        db.RunAsync(userId, async tx =>
        {
            await audit.AppendAsync(tx, new AuditEntry(
                "subscription.rejected", userId, "SUBSCRIPTION", Result: "DENIED",
                Metadata: new Dictionary<string, object?> { ["store"] = store, ["reason"] = reason }));
            return true;
        }, ct);

    private static (string Store, string Credential) ValidatePurchase(PurchaseRequest request)
    {
        var errors = new List<FieldError>();
        var store = StoreOf(request.Store, errors);
        if (string.IsNullOrWhiteSpace(request.ProductId))
        {
            errors.Add(new FieldError("product_id", "REQUIRED"));
        }
        else if (request.ProductId.Length > 128)
        {
            errors.Add(new FieldError("product_id", "TOO_LONG"));
        }

        var apple = store == "APPLE";
        var credential = apple ? request.AppleSignedTransaction : request.GooglePurchaseToken;
        var credentialField = apple ? "apple_signed_transaction" : "google_purchase_token";
        var other = apple ? request.GooglePurchaseToken : request.AppleSignedTransaction;
        if (store is not null)
        {
            CheckCredential(credentialField, credential, apple ? 16384 : 4096, errors);
            if (other is not null)
            {
                errors.Add(new FieldError(apple ? "google_purchase_token" : "apple_signed_transaction", "UNSUPPORTED_VALUE"));
            }
        }

        Throw(errors);
        return (store!, credential!);
    }

    private static (string Store, List<string> Credentials) ValidateRestore(RestoreRequest request)
    {
        var errors = new List<FieldError>();
        var store = StoreOf(request.Store, errors);
        var apple = store == "APPLE";
        var list = (apple ? request.AppleSignedTransactions : request.GooglePurchaseTokens) ?? [];
        var other = apple ? request.GooglePurchaseTokens : request.AppleSignedTransactions;
        if (store is not null)
        {
            var field = apple ? "apple_signed_transactions" : "google_purchase_tokens";
            if (list.Count > MaxRestoreItems)
            {
                errors.Add(new FieldError(field, "TOO_MANY"));
            }

            foreach (var item in list.Take(MaxRestoreItems))
            {
                CheckCredential(field, item, apple ? 16384 : 4096, errors);
            }

            if (other is { Count: > 0 })
            {
                errors.Add(new FieldError(apple ? "google_purchase_tokens" : "apple_signed_transactions", "UNSUPPORTED_VALUE"));
            }
        }

        Throw(errors);
        return (store!, list);
    }

    private static string? StoreOf(string? value, List<FieldError> errors)
    {
        if (value is "APPLE" or "GOOGLE")
        {
            return value;
        }

        errors.Add(new FieldError("store", value is null ? "REQUIRED" : "UNSUPPORTED_VALUE"));
        return null;
    }

    private static void CheckCredential(string field, string? value, int max, List<FieldError> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add(new FieldError(field, "REQUIRED"));
        }
        else if (value.Length > max)
        {
            errors.Add(new FieldError(field, "TOO_LONG"));
        }
    }

    private static void Throw(List<FieldError> errors)
    {
        if (errors.Count > 0)
        {
            throw ProblemException.Validation(errors);
        }
    }
}
