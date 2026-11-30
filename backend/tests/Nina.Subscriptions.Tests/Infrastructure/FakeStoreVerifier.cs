using Nina.Subscriptions.Receipts;

namespace Nina.Subscriptions.Tests.Infrastructure;

/// <summary>
/// Loja fake (Apple e Google) para os testes: o "recibo" enviado é uma chave que o teste registrou antes; chave desconhecida = recibo
/// inválido (como um JWS adulterado). Nenhuma rede nem credencial real.
/// </summary>
public sealed class FakeStoreVerifier : IAppleReceiptVerifier, IGoogleReceiptVerifier
{
    private readonly Dictionary<string, StoreReceipt> _receipts = new(StringComparer.Ordinal);

    public bool Unavailable { get; set; }

    public int Calls { get; private set; }

    public string Register(string credential, StoreReceipt receipt)
    {
        _receipts[credential] = receipt;
        return credential;
    }

    public Task<StoreReceipt> VerifyAsync(string signedTransaction, CancellationToken cancellationToken) =>
        LookupAsync(signedTransaction);

    Task<StoreReceipt> IGoogleReceiptVerifier.VerifyAsync(string purchaseToken, CancellationToken cancellationToken) =>
        LookupAsync(purchaseToken);

    private Task<StoreReceipt> LookupAsync(string credential)
    {
        Calls++;
        if (Unavailable)
        {
            throw new StoreUnavailableException("fake_unavailable");
        }

        return _receipts.TryGetValue(credential, out var receipt)
            ? Task.FromResult(receipt)
            : throw new ReceiptInvalidException("fake_unknown_credential");
    }

    public static StoreReceipt Apple(
        string original, DateTimeOffset expires, string product = "nina.premium.monthly", StoreState state = StoreState.Active,
        Guid? binding = null, DateTimeOffset? graceUntil = null, bool autoRenews = true, string? transaction = null) =>
        new("APPLE", product, original, transaction ?? original + "-tx", state, expires, graceUntil, autoRenews, binding);

    public static StoreReceipt Google(
        string original, DateTimeOffset expires, string product = "nina.premium.monthly", StoreState state = StoreState.Active,
        Guid? binding = null, DateTimeOffset? graceUntil = null, bool autoRenews = true) =>
        new("GOOGLE", product, original, original + "-order", state, expires, graceUntil, autoRenews, binding);
}
