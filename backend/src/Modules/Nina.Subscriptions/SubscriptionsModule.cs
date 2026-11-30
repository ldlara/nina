using Microsoft.Extensions.DependencyInjection.Extensions;
using Nina.Family.Services;
using Nina.Subscriptions.Endpoints;
using Nina.Subscriptions.Receipts;
using Nina.Subscriptions.Services;

namespace Nina.Subscriptions;

/// <summary>
/// Módulo Subscriptions: assinatura e entitlement por família (ADR-0005), validação de recibo Apple/Google atrás de interfaces,
/// assento adicional e o serviço público <see cref="IEntitlementService"/> para os demais módulos.
/// </summary>
public static class SubscriptionsModule
{
    public const string Name = "Subscriptions";

    public static IServiceCollection AddSubscriptionsModule(this IServiceCollection services)
    {
        services.AddOptions<SubscriptionsOptions>().BindConfiguration(SubscriptionsOptions.SectionName);

        // Verificadores de loja: HTTP real, configurado por opções/variáveis de ambiente. Os testes os substituem por fakes.
        services.AddHttpClient<IAppleReceiptVerifier, AppleReceiptVerifier>(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddHttpClient<IGoogleReceiptVerifier, GoogleReceiptVerifier>(c => c.Timeout = TimeSpan.FromSeconds(10));

        services.TryAddSingleton<IdempotencyStore>();   // mesmo guardião de Idempotency-Key do Family (AD-10)
        services.TryAddSingleton<SubscriptionsDb>();
        services.TryAddSingleton<IEntitlementService, EntitlementService>();
        services.TryAddScoped<SubscriptionsRateGate>();
        services.TryAddScoped<EntitlementBuilder>();
        services.TryAddScoped<EntitlementReader>();
        services.TryAddScoped<PurchaseService>();
        services.TryAddScoped<SeatService>();
        return services;
    }

    public static IEndpointRouteBuilder MapSubscriptionsModule(this IEndpointRouteBuilder app) => app.MapSubscriptionsEndpoints();
}
