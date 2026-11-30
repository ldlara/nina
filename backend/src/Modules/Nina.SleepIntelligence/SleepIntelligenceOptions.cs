namespace Nina.SleepIntelligence;

/// <summary>Configuração da camada de aplicação do módulo (seção <c>SleepIntelligence</c>). O motor em si não tem configuração de ambiente.</summary>
public sealed class SleepIntelligenceOptions
{
    public const string SectionName = "SleepIntelligence";

    /// <summary>Nome da connection string do papel <c>nina_worker</c> (<c>ConnectionStrings:Worker</c>), usada só pelo contexto de sistema.</summary>
    public const string WorkerConnectionName = "Worker";

    /// <summary>Teto de leituras (previsão, preferências, dados de referência) por minuto por usuário.</summary>
    public int ReadPerUserPerMinute { get; set; } = 600;

    /// <summary>Teto de escritas de preferências por minuto por usuário.</summary>
    public int WritePerUserPerMinute { get; set; } = 60;

    /// <summary>Quantos dias de histórico entram na previsão (o motor usa 14 dias de estatística e 7 de sonecas/dia; folga para a noite anterior).</summary>
    public int HistoryDays { get; set; } = 21;

    /// <summary>Teto de sessões lidas por previsão (defesa contra bebê com volume anormal; ~6 por dia em 21 dias).</summary>
    public int MaxHistoryRows { get; set; } = 2000;

    /// <summary><c>Cache-Control: private, max-age=</c> de <c>GET /reference-data</c> (contrato: ex. 3600).</summary>
    public int ReferenceDataMaxAgeSeconds { get; set; } = 3600;
}
