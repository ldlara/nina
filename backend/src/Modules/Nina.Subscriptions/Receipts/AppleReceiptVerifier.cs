using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Nina.Subscriptions.Receipts;

/// <summary>
/// Validação Apple: (1) o JWS enviado pelo app é verificado contra a raiz configurada e o <c>bundleId</c>; (2) o estado vigente vem da
/// App Store Server API (<c>GET /inApps/v1/subscriptions/{transactionId}</c>, autenticada com JWT ES256), nunca do JWS do cliente.
/// ATENÇÃO: implementação escrita contra a documentação pública; NÃO foi exercitada contra os servidores reais da Apple.
/// </summary>
internal sealed class AppleReceiptVerifier(HttpClient http, IOptions<SubscriptionsOptions> options, TimeProvider time) : IAppleReceiptVerifier
{
    private const string AutoRenewableType = "Auto-Renewable Subscription";

    public async Task<StoreReceipt> VerifyAsync(string signedTransaction, CancellationToken cancellationToken)
    {
        var apple = options.Value.Apple;
        if (!apple.IsConfigured)
        {
            throw new StoreUnavailableException("apple_not_configured");
        }

        using var root = X509Certificate2.CreateFromPem(apple.RootCertificatePem!);
        using var claimed = JwsSupport.VerifyApple(signedTransaction, root);
        var tx = claimed.RootElement;
        if (Text(tx, "bundleId") != apple.BundleId || Text(tx, "type") != AutoRenewableType)
        {
            throw new ReceiptInvalidException("apple_bundle_or_type");
        }

        var sandbox = Text(tx, "environment") == "Sandbox";
        if (sandbox && !apple.AllowSandbox)
        {
            throw new ReceiptInvalidException("apple_sandbox_not_allowed");
        }

        var original = Text(tx, "originalTransactionId") ?? throw new ReceiptInvalidException("apple_original");
        var transactionId = Text(tx, "transactionId") ?? throw new ReceiptInvalidException("apple_transaction");
        var (status, latestTx, renewal) = await FetchStatusAsync(apple, sandbox, transactionId, original, root, cancellationToken);
        return Map(apple, status, latestTx, renewal);
    }

    private async Task<(int Status, JsonElement Tx, JsonElement? Renewal)> FetchStatusAsync(
        AppleStoreOptions apple, bool sandbox, string transactionId, string original, X509Certificate2 root, CancellationToken ct)
    {
        var baseUrl = (sandbox ? apple.SandboxBaseUrl : apple.ProductionBaseUrl).TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/inApps/v1/subscriptions/{Uri.EscapeDataString(transactionId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateApiToken(apple));
        using var response = await SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            throw new ReceiptInvalidException("apple_unknown_transaction");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new StoreUnavailableException("apple_http_" + (int)response.StatusCode);
        }

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        foreach (var group in body.RootElement.GetProperty("data").EnumerateArray())
        {
            foreach (var last in group.GetProperty("lastTransactions").EnumerateArray())
            {
                if (Text(last, "originalTransactionId") != original)
                {
                    continue;
                }

                using var txDoc = JwsSupport.VerifyApple(last.GetProperty("signedTransactionInfo").GetString()!, root);
                JsonElement? renewal = null;
                if (last.TryGetProperty("signedRenewalInfo", out var renewalJws) && renewalJws.GetString() is { } renewalText)
                {
                    using var renewalDoc = JwsSupport.VerifyApple(renewalText, root);
                    renewal = renewalDoc.RootElement.Clone();
                }

                return (last.GetProperty("status").GetInt32(), txDoc.RootElement.Clone(), renewal);
            }
        }

        throw new ReceiptInvalidException("apple_no_status");
    }

    private static StoreReceipt Map(AppleStoreOptions apple, int status, JsonElement tx, JsonElement? renewal)
    {
        _ = apple;
        var expires = Millis(tx, "expiresDate");
        var revoked = status == 5 || Millis(tx, "revocationDate") is not null;
        var state = status switch
        {
            _ when revoked => StoreState.Revoked,
            1 => StoreState.Active,
            4 => StoreState.GracePeriod,
            _ => StoreState.Expired,
        };
        var grace = renewal is { } r ? Millis(r, "gracePeriodExpiresDate") : null;
        bool? autoRenews = renewal is { } rr && rr.TryGetProperty("autoRenewStatus", out var ars) ? ars.GetInt32() == 1 : null;
        Guid? binding = Guid.TryParse(Text(tx, "appAccountToken"), out var token) ? token : null;
        return new StoreReceipt(
            "APPLE", Text(tx, "productId") ?? throw new ReceiptInvalidException("apple_product"),
            Text(tx, "originalTransactionId")!, Text(tx, "transactionId")!, state, expires, grace, autoRenews, binding);
    }

    private string CreateApiToken(AppleStoreOptions apple)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(apple.PrivateKeyPem!);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var header = JsonSerializer.Serialize(new { alg = "ES256", kid = apple.KeyId, typ = "JWT" });
        var payload = JsonSerializer.Serialize(new { iss = apple.IssuerId, iat = now, exp = now + 1800, aud = "appstoreconnect-v1", bid = apple.BundleId });
        return JwsSupport.SignEs256(header, payload, key);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new StoreUnavailableException("apple_network", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new StoreUnavailableException("apple_timeout", ex);
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.GetString()
            : null;

    private static DateTimeOffset? Millis(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(value.GetRawText(), CultureInfo.InvariantCulture))
            : null;
}
