namespace Nina.Bff;

/// <summary>
/// Superfície pública do módulo Privacy (contrato v1.0.1): exportação de dados, exclusão de conta, requisições de privacidade e auditoria.
/// O BFF apenas expõe e encaminha; autenticação, reautenticação (<c>X-Reauth-Token</c>), papéis, limites e regras vivem na API interna.
/// <c>/legal/documents</c> e <c>/me/consents</c> pertencem ao Identity. Rotas fora da lista não existem no BFF (404).
/// A última rota (<c>/v1/downloads/data-exports/{id}</c>) NÃO consta do contrato (congelado): é o destino do link assinado quando o arquivo está no
/// <c>FileSystemExportStore</c>; sem sessão (a posse do link, curto e de uso único, é a credencial). Com bucket/KMS o link aponta ao storage.
/// </summary>
public static class PrivacyProxyEndpoints
{
    private static readonly (string Method, string Pattern)[] Routes =
    [
        ("GET", "/v1/me/data-exports"),
        ("POST", "/v1/me/data-exports"),
        ("GET", "/v1/me/data-exports/{export_id:guid}"),
        ("POST", "/v1/me/data-exports/{export_id:guid}/download-links"),
        ("GET", "/v1/me/deletion-request"),
        ("POST", "/v1/me/deletion-request"),
        ("DELETE", "/v1/me/deletion-request"),
        ("GET", "/v1/me/privacy-requests"),
        ("POST", "/v1/me/privacy-requests"),
        ("GET", "/v1/me/privacy-requests/{request_id:guid}"),
        ("DELETE", "/v1/me/privacy-requests/{request_id:guid}"),
        ("GET", "/v1/me/audit-events"),
        ("GET", "/v1/babies/{baby_id:guid}/audit-events"),
        ("GET", "/v1/downloads/data-exports/{export_id:guid}"),
    ];

    public static IEndpointRouteBuilder MapPrivacyProxy(this IEndpointRouteBuilder app)
    {
        foreach (var (method, pattern) in Routes)
        {
            app.MapMethods(pattern, [method], (HttpContext context, ApiForwarder forwarder) => forwarder.ForwardAsync(context));
        }

        return app;
    }
}
