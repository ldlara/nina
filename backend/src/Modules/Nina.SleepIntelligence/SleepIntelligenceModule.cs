using Microsoft.Extensions.DependencyInjection.Extensions;
using Nina.SleepIntelligence.Endpoints;

namespace Nina.SleepIntelligence;

/// <summary>
/// Módulo SleepIntelligence: o motor de previsão (biblioteca pura, <see cref="ISleepPredictionEngine"/>) e a camada de aplicação sobre ele:
/// <c>GET /babies/{id}/predictions/sleep</c>, <c>/sleep-preferences</c> (GET, PUT, DELETE) e <c>GET /reference-data</c>, mais a API
/// pública <see cref="ISleepPredictionService"/> para outros módulos (Notifications, no worker). Fontes: ADR-0004, ADR-0005, ADR-0009,
/// <c>specs/sleep-engine-spec.md</c> e <c>contracts/openapi.yaml</c> 1.0.1.
/// </summary>
public static class SleepIntelligenceModule
{
    public const string Name = "SleepIntelligence";

    public static IServiceCollection AddSleepIntelligenceModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(SleepEngineOptions.Default);
        services.TryAddSingleton(_ => ReferenceTable.LoadDefault());
        services.TryAddSingleton<ISleepPredictionEngine>(sp => new SleepPredictionEngine(
            sp.GetRequiredService<ReferenceTable>(),
            sp.GetRequiredService<SleepEngineOptions>(),
            sp.GetRequiredService<TimeProvider>()));

        // Camada de aplicação. NinaDb (papel nina_app) vem do SharedKernel; o worker usa ConnectionStrings:Worker (ver SleepWorkerDb).
        services.AddOptions<SleepIntelligenceOptions>().BindConfiguration(SleepIntelligenceOptions.SectionName);
        services.TryAddSingleton<SleepWorkerDb>();
        services.TryAddSingleton<ISleepFeatureGate, DbSleepFeatureGate>();
        services.TryAddSingleton<ISleepPredictionService, SleepPredictionService>();
        services.TryAddSingleton<SleepPreferencesService>();
        services.TryAddSingleton<ReferenceDataService>();
        return services;
    }

    public static IEndpointRouteBuilder MapSleepIntelligenceModule(this IEndpointRouteBuilder app) => app.MapSleepEndpoints();
}
