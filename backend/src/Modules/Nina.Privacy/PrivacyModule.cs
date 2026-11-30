using Microsoft.Extensions.DependencyInjection.Extensions;
using Nina.Privacy.Endpoints;
using Nina.Privacy.Export;
using Nina.Privacy.Services;
using Nina.Privacy.Worker;

namespace Nina.Privacy;

/// <summary>
/// Módulo Privacy (BE-008, LGPD): exportação de dados, exclusão de conta (Owner, cascata por padrão, janela de arrependimento), requisições de
/// privacidade (demais titulares) e auditoria. Fontes: ADR-0008, ADR-0010, <c>specs/privacy-security-spec.md</c>, <c>specs/database-spec.md</c> (8.4, 10),
/// <c>contracts/openapi.yaml</c> 1.0.1. As rotas de consentimento e documentos legais (<c>/legal/documents</c>, <c>/me/consents</c>) são do Identity.
/// </summary>
public static class PrivacyModule
{
    public const string Name = "Privacy";

    public static IServiceCollection AddPrivacyModule(this IServiceCollection services, IConfiguration? configuration = null)
    {
        var options = services.AddOptions<PrivacyOptions>();
        if (configuration is not null)
        {
            options.Bind(configuration.GetSection(PrivacyOptions.SectionName));
        }

        // Armazenamento do arquivo: sistema de arquivos cifrado por padrão; bucket/KMS (ADR-0006, em aberto) entra trocando IExportStore.
        services.TryAddSingleton<IExportStore, FileSystemExportStore>();
        services.TryAddSingleton<DownloadLinks>();
        services.TryAddSingleton<ExportDocumentBuilder>();
        services.TryAddSingleton<PageTokens>();
        services.TryAddSingleton<PrivacyIdempotency>();

        // Worker (papel nina_worker): sem ConnectionStrings:Worker fica desligado.
        services.TryAddSingleton<WorkerDb>();
        services.TryAddSingleton<PrivacyJobs>();
        services.AddHostedService<PrivacyWorker>();

        services.TryAddSingleton<PrivacyDb>();
        services.TryAddScoped<PrivacyRateGate>();
        services.TryAddScoped<ExportService>();
        services.TryAddScoped<DeletionService>();
        services.TryAddScoped<PrivacyRequestService>();
        services.TryAddScoped<AuditService>();
        return services;
    }

    public static IEndpointRouteBuilder MapPrivacyModule(this IEndpointRouteBuilder app) => app.MapPrivacyEndpoints();
}
