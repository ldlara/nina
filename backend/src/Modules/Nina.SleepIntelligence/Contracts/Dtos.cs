namespace Nina.SleepIntelligence.Contracts;

/// <summary><c>SleepPrediction.confidence</c>: três níveis (<c>BUILDING</c>, <c>FAIR</c>, <c>GOOD</c>), nunca percentual (UX 4.5).</summary>
public sealed record ConfidenceDto(string Level);

/// <summary>Explicação localizável: chave de mensagem + parâmetros (o cliente monta o texto).</summary>
public sealed record ExplanationDto(string Key, IReadOnlyDictionary<string, object> Params);

/// <summary>
/// <c>SleepPrediction</c> do contrato v1.0.1. A previsão é um valor derivado e nunca persistido (RB-001, INV-05): o <see cref="Id"/> é
/// determinístico (mesmo bebê, tipo, modelo e entradas = mesmo id) e <see cref="Version"/> = <see cref="InputsVersion"/> = sequência de
/// sincronização do bebê (<c>baby_sync_head.last_sequence</c>) usada no cálculo.
/// </summary>
public sealed record SleepPredictionDto(
    Guid Id,
    Guid BabyId,
    long Version,
    string Kind,
    DateTimeOffset PredictedStart,
    DateTimeOffset? PredictedEnd,
    ConfidenceDto Confidence,
    ExplanationDto Explanation,
    bool BaselineOnly,
    string ModelVersion,
    DateTimeOffset ComputedAt,
    long InputsVersion);

/// <summary><c>SleepPredictionResponse</c> do contrato: <c>status</c> em <c>AVAILABLE</c> | <c>SLEEPING</c> | <c>INSUFFICIENT_DATA</c>.</summary>
public sealed record SleepPredictionResponseDto(string Status, string DisclaimerKey, IReadOnlyList<SleepPredictionDto> Predictions);

/// <summary>
/// <c>SleepPreferences</c> do contrato. Campos nulos = padrão por idade. Bebê sem preferências salvas: <c>version = 0</c> e
/// <c>updated_at</c> = criação do bebê.
/// </summary>
public sealed record SleepPreferencesDto(Guid BabyId, int? TargetNapCount, string? BedtimeFrom, string? BedtimeTo, long Version, DateTimeOffset UpdatedAt);
