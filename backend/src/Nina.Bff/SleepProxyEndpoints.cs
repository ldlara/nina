namespace Nina.Bff;

/// <summary>
/// Superfície pública do módulo SleepIntelligence (contrato 1.0.1): previsão de sono, preferências de sono (GET, PUT, DELETE) e dados de
/// referência. O BFF apenas expõe e encaminha (corpo, <c>Authorization</c>, <c>If-Match</c>, query e cabeçalhos do contrato; devolve <c>ETag</c>);
/// autenticação, vínculo com o bebê, papéis, entitlement (flags) e validação vivem na API interna. Rotas fora desta lista não existem no BFF (404).
/// </summary>
public static class SleepProxyEndpoints
{
    private static readonly (string Method, string Pattern)[] Routes =
    [
        ("GET", "/v1/babies/{baby_id:guid}/predictions/sleep"),
        ("GET", "/v1/babies/{baby_id:guid}/sleep-preferences"),
        ("PUT", "/v1/babies/{baby_id:guid}/sleep-preferences"),
        ("DELETE", "/v1/babies/{baby_id:guid}/sleep-preferences"),
        ("GET", "/v1/reference-data"),
    ];

    public static IEndpointRouteBuilder MapSleepProxy(this IEndpointRouteBuilder app)
    {
        foreach (var (method, pattern) in Routes)
        {
            app.MapMethods(pattern, [method], (HttpContext context, ApiForwarder forwarder) => forwarder.ForwardAsync(context));
        }

        return app;
    }
}
