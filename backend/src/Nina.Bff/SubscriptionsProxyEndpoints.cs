namespace Nina.Bff;

/// <summary>
/// Superfície pública do módulo Subscriptions (contrato v1.0.1): entitlement, compra, restauração e assento familiar. O BFF apenas expõe e
/// encaminha (corpo, <c>Authorization</c>, <c>Idempotency-Key</c>); autenticação, validação de recibo, regras de assento e limites vivem na
/// API interna. Rotas fora da lista (por exemplo webhooks das lojas, que não fazem parte do contrato) não existem no BFF (404).
/// </summary>
public static class SubscriptionsProxyEndpoints
{
    private static readonly (string Method, string Pattern)[] Routes =
    [
        ("GET", "/v1/me/entitlements"),
        ("POST", "/v1/subscriptions/purchases"),
        ("POST", "/v1/subscriptions/restore"),
        ("PUT", "/v1/subscriptions/family-seat"),
        ("DELETE", "/v1/subscriptions/family-seat"),
    ];

    public static IEndpointRouteBuilder MapSubscriptionsProxy(this IEndpointRouteBuilder app)
    {
        foreach (var (method, pattern) in Routes)
        {
            app.MapMethods(pattern, [method], (HttpContext context, ApiForwarder forwarder) => forwarder.ForwardAsync(context));
        }

        return app;
    }
}
