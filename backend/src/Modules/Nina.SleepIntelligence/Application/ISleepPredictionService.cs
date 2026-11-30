using Nina.SleepIntelligence.Contracts;

namespace Nina.SleepIntelligence;

/// <summary>
/// Previsão corrente de um bebê já pronta para o contrato (<see cref="Response"/>) e o resultado bruto do motor (<see cref="Result"/>, com idade,
/// plano de rotina, qualidade de dados e metadados de reprodutibilidade). <see cref="BabyTimeZoneId"/> é o fuso IANA do bebê (para o consumidor
/// converter as faixas em hora local, por exemplo ao agendar um aviso).
/// </summary>
public sealed record SleepPredictionSnapshot(
    Guid BabyId,
    string BabyTimeZoneId,
    long InputsVersion,
    SleepPredictionResult Result,
    SleepPredictionResponseDto Response);

/// <summary>
/// API pública e estável do módulo para outros módulos (ex.: Notifications, no worker). Calcula a previsão a partir dos registros de Tracking
/// (<c>sleep_session</c>), do perfil do bebê e das preferências, sem passar por HTTP. Valores derivados, nunca persistidos (RB-001, INV-05).
/// <para>
/// Duas portas, com papéis de banco diferentes:
/// <list type="bullet">
/// <item><see cref="GetCurrentAsync"/>/<see cref="GetAsOfAsync"/>: contexto de SISTEMA, papel <c>nina_worker</c> (<c>ConnectionStrings:Worker</c>); sem usuário,
/// sem checagem de vínculo e sem entitlement. Quem chama decide quem pode receber o resultado (ex.: <c>nina.user_has_feature</c>, concedido ao worker).</item>
/// <item><see cref="GetForUserAsync"/>: contexto de USUÁRIO (<c>nina_app</c> + RLS): vínculo ativo com o bebê (<c>404</c> sem vínculo, <c>403 ACCESS_REVOKED</c>) e flag
/// <c>sleep.predictions</c>. É o que o endpoint HTTP usa.</item>
/// </list>
/// </para>
/// </summary>
public interface ISleepPredictionService
{
    /// <summary>Previsão no instante atual (<see cref="TimeProvider"/>), como <c>nina_worker</c>. <c>null</c> se o bebê não existe ou foi excluído.</summary>
    Task<SleepPredictionSnapshot?> GetCurrentAsync(Guid babyId, CancellationToken cancellationToken = default);

    /// <summary>Como <see cref="GetCurrentAsync"/>, em um instante de referência explícito (recálculo reprodutível e testes).</summary>
    Task<SleepPredictionSnapshot?> GetAsOfAsync(Guid babyId, DateTimeOffset asOf, CancellationToken cancellationToken = default);

    /// <summary>Previsão para um cuidador (RLS + papel + flag). Lança <c>ProblemException</c> 404/403 conforme o contrato.</summary>
    Task<SleepPredictionSnapshot> GetForUserAsync(Guid userId, Guid babyId, CancellationToken cancellationToken = default);
}
