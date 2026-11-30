using Nina.SharedKernel.Data;
using Nina.SharedKernel.Http;

namespace Nina.SleepIntelligence;

/// <summary>Chaves das flags do módulo (<c>feature_flag.flag_key</c>, ADR-0005). Nascem <c>OPEN</c> no seed; o produto decide o que é premium.</summary>
public static class SleepFeatures
{
    public const string Predictions = "sleep.predictions";
    public const string Preferences = "sleep.preferences";
}

/// <summary>Resultado da checagem de uma flag para um usuário. <see cref="Reason"/> usa o vocabulário de <c>Feature.reason</c> do contrato.</summary>
public sealed record FeatureDecision(bool Enabled, string? Reason)
{
    public const string PremiumRequired = "PREMIUM_REQUIRED";
    public const string FlagOff = "FLAG_OFF";

    public static FeatureDecision Allowed { get; } = new(true, null);
}

/// <summary>
/// PONTO DE EXTENSÃO de entitlement (ADR-0005, RB-009): decide, no servidor, se o usuário pode usar uma funcionalidade do módulo.
/// A implementação padrão (<see cref="DbSleepFeatureGate"/>) consulta só as tabelas <c>feature_flag</c>, <c>plan_feature</c> e o plano vigente
/// (<c>nina.my_has_feature</c>); o módulo Subscriptions pode registrar outra implementação (por exemplo com cache ou regras de assento) com
/// <c>services.AddSingleton&lt;ISleepFeatureGate, ...&gt;()</c> DEPOIS de <c>AddSleepIntelligenceModule</c>: a última registrada vence.
/// </summary>
public interface ISleepFeatureGate
{
    Task<FeatureDecision> EvaluateAsync(Guid userId, string flagKey, CancellationToken cancellationToken);
}

/// <summary>Implementação padrão: status da flag (<c>OPEN</c>/<c>GATED</c>/<c>DISABLED</c>) e <c>plan_feature</c> do plano da família. Flag inexistente = bloqueada.</summary>
internal sealed class DbSleepFeatureGate(NinaDb db) : ISleepFeatureGate
{
    public Task<FeatureDecision> EvaluateAsync(Guid userId, string flagKey, CancellationToken cancellationToken) =>
        db.InTransactionAsync(
            userId,
            async tx =>
            {
                var row = await tx.QueryFirstAsync(
                    """
                    SELECT nina.my_has_feature(@flag), (SELECT f.status FROM nina.feature_flag f WHERE f.flag_key = @flag)
                    """,
                    r => new { Enabled = r.GetBoolean(0), Status = r.IsDBNull(1) ? null : r.GetString(1) },
                    Db.Text("flag", flagKey));
                return row is { Enabled: true }
                    ? FeatureDecision.Allowed
                    : new FeatureDecision(false, row?.Status == "GATED" ? FeatureDecision.PremiumRequired : FeatureDecision.FlagOff);
            },
            cancellationToken);
}

internal static class FeatureGateExtensions
{
    /// <summary>Exige a flag; recusa com <c>403</c> (<c>PREMIUM_REQUIRED</c> ou <c>FLAG_OFF</c>), os códigos do vocabulário de entitlement do contrato.</summary>
    public static async Task RequireAsync(this ISleepFeatureGate gate, Guid userId, string flagKey, CancellationToken cancellationToken)
    {
        var decision = await gate.EvaluateAsync(userId, flagKey, cancellationToken);
        if (!decision.Enabled)
        {
            var code = decision.Reason ?? FeatureDecision.FlagOff;
            throw ProblemException.Forbidden(code, code == FeatureDecision.PremiumRequired ? "Premium required" : "Feature disabled");
        }
    }
}
