namespace Nina.Subscriptions;

/// <summary>
/// Configuração do módulo Subscriptions (seção <c>Subscriptions</c>). Credenciais das lojas entram só por configuração/variável de
/// ambiente (ex.: <c>Subscriptions__Apple__PrivateKeyPem</c>); nada disso tem valor no repositório.
/// </summary>
public sealed class SubscriptionsOptions
{
    public const string SectionName = "Subscriptions";

    /// <summary>
    /// Produto da loja para o código do plano do banco (<c>plan.code</c>). Identificadores provisórios: os produtos reais ainda não
    /// foram criados nas lojas (preço fora do escopo, ADR-0005); produto desconhecido é recusado (<c>409 PURCHASE_CONFLICT</c>).
    /// </summary>
    public Dictionary<string, string> ProductPlans { get; set; } = new(StringComparer.Ordinal)
    {
        ["nina.premium.monthly"] = "premium",
        ["nina.premium.yearly"] = "premium",
    };

    /// <summary>Validade do cache offline do entitlement no app (D-31), limitada ao fim da assinatura.</summary>
    public int CacheTtlHours { get; set; } = 24;

    /// <summary>
    /// Recusa recibo sem vínculo de conta (<c>appAccountToken</c> Apple / <c>obfuscatedExternalAccountId</c> Google) igual ao usuário.
    /// Padrão <c>false</c> enquanto os clientes não enviam o vínculo na compra; a unicidade por loja+transação no banco vale sempre.
    /// </summary>
    public bool RequireAccountBinding { get; set; }

    public SubscriptionsRateLimits RateLimits { get; set; } = new();

    public AppleStoreOptions Apple { get; set; } = new();

    public GoogleStoreOptions Google { get; set; } = new();
}

/// <summary>Limites de taxa por usuário (SEC-040).</summary>
public sealed class SubscriptionsRateLimits
{
    public int RequestsPerUserPerMinute { get; set; } = 120;

    /// <summary>Compras e restaurações chamam a loja; o teto protege a cota do provedor.</summary>
    public int StoreCallsPerUserPerHour { get; set; } = 30;

    public int SeatChangesPerUserPerHour { get; set; } = 20;
}

/// <summary>App Store Server API (StoreKit 2). Sem estes valores a validação falha fechada (<c>503 STORE_UNAVAILABLE</c>).</summary>
public sealed class AppleStoreOptions
{
    public string? BundleId { get; set; }

    /// <summary>Issuer ID da chave de API (App Store Connect).</summary>
    public string? IssuerId { get; set; }

    public string? KeyId { get; set; }

    /// <summary>Chave privada P-256 (PEM PKCS#8) da chave de API.</summary>
    public string? PrivateKeyPem { get; set; }

    /// <summary>Certificado raiz da cadeia dos JWS da Apple (Apple Root CA G3, PEM). Âncora de confiança da assinatura.</summary>
    public string? RootCertificatePem { get; set; }

    public string ProductionBaseUrl { get; set; } = "https://api.storekit.itunes.apple.com";

    public string SandboxBaseUrl { get; set; } = "https://api.storekit-sandbox.itunes.apple.com";

    /// <summary>Aceita transações do ambiente Sandbox (TestFlight/revisão). Mantenha <c>false</c> em produção estrita.</summary>
    public bool AllowSandbox { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BundleId) && !string.IsNullOrWhiteSpace(IssuerId) && !string.IsNullOrWhiteSpace(KeyId)
        && !string.IsNullOrWhiteSpace(PrivateKeyPem) && !string.IsNullOrWhiteSpace(RootCertificatePem);
}

/// <summary>Google Play Developer API (<c>purchases.subscriptionsv2</c>) com conta de serviço.</summary>
public sealed class GoogleStoreOptions
{
    public string? PackageName { get; set; }

    public string? ServiceAccountEmail { get; set; }

    /// <summary>Chave privada RSA (PEM PKCS#8) da conta de serviço.</summary>
    public string? PrivateKeyPem { get; set; }

    public string BaseUrl { get; set; } = "https://androidpublisher.googleapis.com";

    public string TokenUrl { get; set; } = "https://oauth2.googleapis.com/token";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(PackageName) && !string.IsNullOrWhiteSpace(ServiceAccountEmail) && !string.IsNullOrWhiteSpace(PrivateKeyPem);
}
