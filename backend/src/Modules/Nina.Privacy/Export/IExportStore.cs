namespace Nina.Privacy.Export;

/// <summary>
/// Armazenamento do arquivo de exportação (privacy-spec 5.4: cifrado em repouso, apagado ao expirar). A infraestrutura real
/// (bucket/KMS, ADR-0006) é decisão em aberto: troque a implementação registrada. A chave (<paramref name="key"/>) é uma referência
/// opaca gerada pelo módulo (nunca um caminho informado por usuário); implementações validam o formato antes de tocar o meio físico.
/// </summary>
public interface IExportStore
{
    /// <summary>Grava (ou substitui) o conteúdo; o meio físico deve cifrá-lo em repouso.</summary>
    Task SaveAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>Lê o conteúdo; <c>null</c> se não existe (apagado/expirado) ou não decifra.</summary>
    Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken);

    /// <summary>Apaga o conteúdo (idempotente).</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>Referências de arquivo: determinísticas a partir do id do pedido (permite apagar mesmo após <c>file_ref</c> ser zerado no banco).</summary>
public static class ExportKeys
{
    public static string For(Guid exportId) => $"exports/{exportId:N}.json";

    public static bool IsValid(string key) =>
        key.Length == 45 && key.StartsWith("exports/", StringComparison.Ordinal) && key.EndsWith(".json", StringComparison.Ordinal)
        && Guid.TryParseExact(key.AsSpan(8, 32), "N", out _);
}
