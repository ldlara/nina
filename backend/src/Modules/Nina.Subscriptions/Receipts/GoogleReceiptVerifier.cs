using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Nina.Subscriptions.Receipts;

/// <summary>
/// Validação Google: consulta <c>purchases.subscriptionsv2.get</c> com token OAuth de conta de serviço (JWT RS256). O identificador
/// estável da assinatura é o SHA-256 do token (o token em si não é guardado). Mapeia estados de <c>subscriptionState</c>.
/// ATENÇÃO: implementação escrita contra a documentação pública; NÃO foi exercitada contra os servidores reais do Google.
/// </summary>
internal sealed class GoogleReceiptVerifier(HttpClient http, IOptions<SubscriptionsOptions> options, TimeProvider time) : IGoogleReceiptVerifier
{
    private const string Scope = "https://www.googleapis.com/auth/androidpublisher";

    public async Task<StoreReceipt> VerifyAsync(string purchaseToken, CancellationToken cancellationToken)
    {
        var google = options.Value.Google;
        if (!google.IsConfigured)
        {
            throw new StoreUnavailableException("google_not_configured");
        }

        var access = await GetAccessTokenAsync(google, cancellationToken);
        var url = $"{google.BaseUrl.TrimEnd('/')}/androidpublisher/v3/applications/{Uri.EscapeDataString(google.PackageName!)}"
                  + $"/purchases/subscriptionsv2/tokens/{Uri.EscapeDataString(purchaseToken)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.Gone)
        {
            throw new ReceiptInvalidException("google_unknown_token");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new StoreUnavailableException("google_http_" + (int)response.StatusCode);
        }

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return Map(body.RootElement, purchaseToken);
    }

    private static StoreReceipt Map(JsonElement root, string purchaseToken)
    {
        var item = root.GetProperty("lineItems").EnumerateArray().FirstOrDefault();
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ReceiptInvalidException("google_no_line_item");
        }

        var product = item.GetProperty("productId").GetString() ?? throw new ReceiptInvalidException("google_product");
        DateTimeOffset? expires = item.TryGetProperty("expiryTime", out var e) && e.GetString() is { } et
            ? DateTimeOffset.Parse(et, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
            : null;
        var state = StateOf(root);
        bool? autoRenews = item.TryGetProperty("autoRenewingPlan", out var plan) && plan.TryGetProperty("autoRenewEnabled", out var ar) ? ar.GetBoolean() : null;
        Guid? binding = root.TryGetProperty("externalAccountIdentifiers", out var ids)
                        && ids.TryGetProperty("obfuscatedExternalAccountId", out var acc)
                        && Guid.TryParse(acc.GetString(), out var g) ? g : null;
        var order = root.TryGetProperty("latestOrderId", out var o) ? o.GetString() : null;
        var original = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(purchaseToken)));
        var graceUntil = state == StoreState.GracePeriod ? expires : null;
        return new StoreReceipt("GOOGLE", product, original, order ?? original, state, expires, graceUntil, autoRenews, binding);
    }

    private static StoreState StateOf(JsonElement root)
    {
        if (root.TryGetProperty("canceledStateContext", out var canceled) && canceled.TryGetProperty("developerInitiatedCancellation", out _))
        {
            return StoreState.Revoked;
        }

        return root.GetProperty("subscriptionState").GetString() switch
        {
            "SUBSCRIPTION_STATE_ACTIVE" or "SUBSCRIPTION_STATE_CANCELED" => StoreState.Active,
            "SUBSCRIPTION_STATE_IN_GRACE_PERIOD" => StoreState.GracePeriod,
            "SUBSCRIPTION_STATE_PENDING" => StoreState.Pending,
            _ => StoreState.Expired,   // ON_HOLD, PAUSED, EXPIRED, PENDING_PURCHASE_CANCELED e valores novos: sem acesso (falha fechada)
        };
    }

    private async Task<string> GetAccessTokenAsync(GoogleStoreOptions google, CancellationToken ct)
    {
        using var key = RSA.Create();
        key.ImportFromPem(google.PrivateKeyPem!);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var header = JsonSerializer.Serialize(new { alg = "RS256", typ = "JWT" });
        var claims = JsonSerializer.Serialize(new { iss = google.ServiceAccountEmail, scope = Scope, aud = google.TokenUrl, iat = now, exp = now + 1800 });
        var assertion = JwsSupport.SignRs256(header, claims, key);
        using var request = new HttpRequestMessage(HttpMethod.Post, google.TokenUrl)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion,
            }),
        };
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new StoreUnavailableException("google_token_http_" + (int)response.StatusCode);
        }

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.GetProperty("access_token").GetString() ?? throw new StoreUnavailableException("google_token_empty");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new StoreUnavailableException("google_network", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new StoreUnavailableException("google_timeout", ex);
        }
    }
}
