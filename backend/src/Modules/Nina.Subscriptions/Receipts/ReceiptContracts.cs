namespace Nina.Subscriptions.Receipts;

/// <summary>Estado da assinatura segundo a loja (já extraído do recibo/consulta; o servidor ainda o confronta com o relógio).</summary>
public enum StoreState
{
    Active,
    GracePeriod,
    Expired,
    Revoked,
    Pending,
}

/// <summary>Resultado da validação junto à loja. <c>AccountBinding</c> = vínculo de conta posto pelo app na compra, quando existir.</summary>
public sealed record StoreReceipt(
    string Store,
    string ProductId,
    string OriginalTransactionRef,
    string TransactionRef,
    StoreState State,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? GraceUntil,
    bool? AutoRenews,
    Guid? AccountBinding);

/// <summary>Valida a transação assinada (JWS StoreKit 2) com a App Store Server API.</summary>
public interface IAppleReceiptVerifier
{
    /// <exception cref="ReceiptInvalidException">Recibo inválido, adulterado ou de outro app.</exception>
    /// <exception cref="StoreUnavailableException">Loja inacessível ou integração não configurada (falha fechada).</exception>
    Task<StoreReceipt> VerifyAsync(string signedTransaction, CancellationToken cancellationToken);
}

/// <summary>Valida o token de compra com a Google Play Developer API.</summary>
public interface IGoogleReceiptVerifier
{
    /// <exception cref="ReceiptInvalidException">Token inválido ou inexistente.</exception>
    /// <exception cref="StoreUnavailableException">Loja inacessível ou integração não configurada (falha fechada).</exception>
    Task<StoreReceipt> VerifyAsync(string purchaseToken, CancellationToken cancellationToken);
}

/// <summary>A loja não reconhece o recibo (ou a assinatura não confere). O texto é só diagnóstico interno; nunca vai ao cliente.</summary>
public sealed class ReceiptInvalidException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>Não foi possível consultar a loja (rede, credencial ausente ou recusada).</summary>
public sealed class StoreUnavailableException(string reason, Exception? inner = null) : Exception(reason, inner);

/// <summary>Estado efetivo calculado no servidor (RB-009, INV-25): <c>Status</c> é ACTIVE|GRACE|EXPIRED|REVOKED; <c>AccessUntil</c> encerra o acesso.</summary>
internal readonly record struct EvaluatedReceipt(string Status, DateTimeOffset ExpiresAt, DateTimeOffset AccessUntil);

internal static class ReceiptEvaluator
{
    /// <summary>Confronta o que a loja informou com o relógio do servidor; nada vem do cliente.</summary>
    public static EvaluatedReceipt Evaluate(StoreReceipt receipt, DateTimeOffset now)
    {
        var expires = receipt.ExpiresAt ?? now;
        return receipt.State switch
        {
            StoreState.Revoked => new EvaluatedReceipt("REVOKED", expires, expires),
            StoreState.GracePeriod when receipt.GraceUntil is { } grace && grace > now => new EvaluatedReceipt("GRACE", expires, grace),
            StoreState.Active or StoreState.GracePeriod when expires > now => new EvaluatedReceipt("ACTIVE", expires, expires),
            _ => new EvaluatedReceipt("EXPIRED", expires, expires),
        };
    }
}
