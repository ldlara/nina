namespace Nina.Privacy;

/// <summary>Configuração do módulo Privacy (seção <c>Privacy</c>). Infraestrutura real (bucket/KMS) é decisão em aberto (ADR-0006): tudo aqui é configurável.</summary>
public sealed class PrivacyOptions
{
    public const string SectionName = "Privacy";

    /// <summary>Validade do arquivo de exportação em dias (privacy-spec 4: "Exportações DSAR geradas: 7 dias").</summary>
    public int ExportRetentionDays { get; set; } = 7;

    /// <summary>Validade do link de download em segundos (contrato: no máximo 5 min; o banco limita a 30..300).</summary>
    public int DownloadLinkTtlSeconds { get; set; } = 300;

    /// <summary>
    /// Base pública dos links (ex.: <c>https://api.nina.app/v1</c>, o BFF). Sem valor, usa o esquema/host da requisição (só serve em
    /// desenvolvimento: atrás do BFF o host visto pela API é interno).
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    public PrivacyExportOptions Export { get; set; } = new();

    public PrivacyWorkerOptions Worker { get; set; } = new();

    public PrivacyRateLimits RateLimits { get; set; } = new();

    /// <summary>Retenção da resposta guardada por <c>Idempotency-Key</c> (contrato: 24 h).</summary>
    public int IdempotencyRetentionHours { get; set; } = 24;
}

/// <summary>Armazenamento do arquivo de exportação (implementação em sistema de arquivos; troque <c>IExportStore</c> para bucket/KMS).</summary>
public sealed class PrivacyExportOptions
{
    /// <summary>Diretório raiz do <c>FileSystemExportStore</c>. Sem valor: <c>nina-exports</c> no diretório temporário do sistema.</summary>
    public string? Directory { get; set; }
}

/// <summary>Worker de privacidade: usa o login <c>ConnectionStrings:Worker</c> (membro de <c>nina_worker</c>). Sem ele o worker fica desligado.</summary>
public sealed class PrivacyWorkerOptions
{
    public bool Enabled { get; set; } = true;

    public int PollSeconds { get; set; } = 30;

    public int BatchSize { get; set; } = 25;
}

/// <summary>Limites de taxa por usuário (SEC-040). Excesso gera <c>429</c> + <c>Retry-After</c>.</summary>
public sealed class PrivacyRateLimits
{
    public int RequestsPerUserPerMinute { get; set; } = 300;

    /// <summary>Pedidos de exportação por dia por usuário (contrato: <c>429</c>).</summary>
    public int ExportsPerUserPerDay { get; set; } = 5;

    /// <summary>Links de download por exportação por dia (contrato: <c>429</c>).</summary>
    public int DownloadLinksPerExportPerDay { get; set; } = 10;

    /// <summary>Exclusão de conta e requisições de privacidade (a reautenticação já limita; isto limita por usuário).</summary>
    public int SensitivePerUserPerHour { get; set; } = 10;

    /// <summary>Downloads por IP por minuto na rota pública do link.</summary>
    public int DownloadsPerIpPerMinute { get; set; } = 30;
}
