using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Export;

/// <summary>
/// Implementação em sistema de arquivos: AES-256-GCM em repouso (chave derivada do segredo mestre, finalidade <c>export-file</c>; a chave do
/// arquivo está amarrada à referência pelo AAD), nome de arquivo derivado só de um GUID validado e caminho final conferido dentro do diretório
/// raiz. Serve ao desenvolvimento e a implantações com volume persistente; bucket/KMS entra por outra implementação de <see cref="IExportStore"/>.
/// </summary>
public sealed class FileSystemExportStore : IExportStore
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly string _root;
    private readonly byte[] _key;

    public FileSystemExportStore(IOptions<PrivacyOptions> options, SecretKeys keys)
    {
        var configured = options.Value.Export.Directory;
        _root = Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? Path.Combine(Path.GetTempPath(), "nina-exports") : configured);
        _key = keys.Derive("export-file");
    }

    public async Task SaveAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var path = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[content.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(_key, TagSize))
        {
            aes.Encrypt(nonce, content.Span, cipher, tag, Encoding.UTF8.GetBytes(key));
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(nonce, cancellationToken);
            await stream.WriteAsync(tag, cancellationToken);
            await stream.WriteAsync(cipher, cancellationToken);
        }

        File.Move(temp, path, overwrite: true);
    }

    public async Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = Resolve(key);
        if (!File.Exists(path))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        if (bytes.Length < NonceSize + TagSize)
        {
            return null;
        }

        var plain = new byte[bytes.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(bytes.AsSpan(0, NonceSize), bytes.AsSpan(NonceSize + TagSize), bytes.AsSpan(NonceSize, TagSize), plain, Encoding.UTF8.GetBytes(key));
            return plain;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        File.Delete(Resolve(key));   // idempotente: File.Delete não falha se o arquivo não existe
        return Task.CompletedTask;
    }

    private string Resolve(string key)
    {
        if (!ExportKeys.IsValid(key))
        {
            throw new ArgumentException("Referência de exportação inválida.", nameof(key));
        }

        var full = Path.GetFullPath(Path.Combine(_root, key));
        return full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : throw new ArgumentException("Referência de exportação fora do diretório.", nameof(key));
    }
}
