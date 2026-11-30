using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Nina.SharedKernel.Data;
using Nina.SharedKernel.Http;
using Nina.SleepIntelligence.Contracts;
using Nina.SleepIntelligence.Persistence;

namespace Nina.SleepIntelligence;

/// <summary>
/// Camada de aplicação da previsão: carrega o histórico do banco (<c>sleep_session</c> do Tracking), monta a entrada do motor, calcula e
/// formata para o contrato. NÃO altera o motor nem os valores clínicos; só alimenta parâmetros editáveis em banco (<c>age.corrected_window_months</c>).
/// </summary>
internal sealed class SleepPredictionService(
    NinaDb appDb,
    SleepWorkerDb workerDb,
    ReferenceTable table,
    ISleepFeatureGate gate,
    TimeProvider time,
    IOptions<SleepIntelligenceOptions> options) : ISleepPredictionService
{
    private sealed record Loaded(BabyRow Baby, long InputsVersion, SleepPreferences Preferences, IReadOnlyList<SleepRecord> History, int CorrectedWindowMonths);

    public Task<SleepPredictionSnapshot?> GetCurrentAsync(Guid babyId, CancellationToken cancellationToken = default) =>
        GetAsOfAsync(babyId, time.GetUtcNow(), cancellationToken);

    public async Task<SleepPredictionSnapshot?> GetAsOfAsync(Guid babyId, DateTimeOffset asOf, CancellationToken cancellationToken = default)
    {
        var loaded = await workerDb.Database.InTransactionAsync(null, tx => LoadAsync(tx, babyId, asOf, system: true), cancellationToken);
        return loaded is null ? null : Compute(babyId, loaded, asOf);
    }

    public async Task<SleepPredictionSnapshot> GetForUserAsync(Guid userId, Guid babyId, CancellationToken cancellationToken = default)
    {
        var asOf = time.GetUtcNow();
        var loaded = await appDb.InTransactionAsync(
            userId,
            async tx =>
            {
                var access = await BabyAccess.ResolveAsync(tx, babyId);
                access.RequireRead();
                return await LoadAsync(tx, babyId, asOf, system: false);
            },
            cancellationToken) ?? throw ProblemException.NotFound();

        // Entitlement depois do vínculo: quem não é cuidador do bebê recebe 404, nunca a recusa da flag (sem oráculo sobre bebês alheios).
        await gate.RequireAsync(userId, SleepFeatures.Predictions, cancellationToken);
        return Compute(babyId, loaded, asOf);
    }

    private async Task<Loaded?> LoadAsync(DbTx tx, Guid babyId, DateTimeOffset asOf, bool system)
    {
        var inputsVersion = await SleepStore.GetHeadAsync(tx, babyId, system);
        var baby = await SleepStore.GetBabyAsync(tx, babyId);
        if (baby is null)
        {
            return null;
        }

        var prefs = (await SleepStore.GetPreferencesAsync(tx, babyId, forUpdate: false))?.ToPreferences() ?? SleepPreferences.None;
        var since = asOf.AddDays(-options.Value.HistoryDays);
        var history = await SleepStore.GetHistoryAsync(tx, babyId, since, options.Value.MaxHistoryRows);
        var window = await SleepStore.GetCorrectedWindowMonthsAsync(tx);
        return new Loaded(baby, inputsVersion, prefs, history, window);
    }

    private SleepPredictionSnapshot Compute(Guid babyId, Loaded loaded, DateTimeOffset asOf)
    {
        var engine = new SleepPredictionEngine(table, EngineOptionsFor(loaded), time);
        var request = new SleepPredictionRequest(
            new BabyProfile(loaded.Baby.BirthDate, loaded.Baby.DueDate, loaded.Baby.TimeZoneId), loaded.History, loaded.Preferences);
        var result = engine.Predict(request, asOf);
        return new SleepPredictionSnapshot(babyId, loaded.Baby.TimeZoneId, loaded.InputsVersion, result, ToContract(babyId, loaded.InputsVersion, result));
    }

    /// <summary>
    /// A política de idade corrigida é parâmetro de banco (ADR-0005/0009): a janela em meses vira o limite em dias da idade cronológica, com a mesma
    /// regra de <c>nina.age_calculation</c> (<c>hoje &lt; nascimento + N meses</c>), para o perfil do bebê e a previsão usarem a mesma idade.
    /// </summary>
    private static SleepEngineOptions EngineOptionsFor(Loaded loaded)
    {
        var windowEnd = loaded.Baby.BirthDate.AddMonths(loaded.CorrectedWindowMonths);
        var maxChronologicalDays = windowEnd.DayNumber - loaded.Baby.BirthDate.DayNumber - 1;
        return SleepEngineOptions.Default with
        {
            AgeCorrection = SleepEngineOptions.Default.AgeCorrection with { MaxChronologicalDays = maxChronologicalDays },
        };
    }

    internal static SleepPredictionResponseDto ToContract(Guid babyId, long inputsVersion, SleepPredictionResult result) => new(
        ContractNames.Of(result.Status),
        result.DisclaimerKey,
        [.. result.Predictions.Select(p => new SleepPredictionDto(
            PredictionId(babyId, p.Kind, result),
            babyId,
            inputsVersion,
            ContractNames.Of(p.Kind),
            p.PredictedStart,
            p.PredictedEnd,
            new ConfidenceDto(ContractNames.Of(p.Confidence)),
            new ExplanationDto(p.Explanation.Key, p.Explanation.Params),
            p.BaselineOnly,
            result.ModelVersion,
            result.ComputedAt,
            inputsVersion))]);

    /// <summary>Id determinístico (UUID a partir de SHA-256): mesmo bebê, tipo, modelo e entradas = mesmo id; muda quando a entrada muda (RF-012-A6).</summary>
    private static Guid PredictionId(Guid babyId, PredictionKind kind, SleepPredictionResult result)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{babyId:N}|{ContractNames.Of(kind)}|{result.ModelVersion}|{result.ReferenceTableHash}|{result.InputsFingerprint}"));
        Span<byte> bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
