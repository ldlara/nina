using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Export;

/// <summary>
/// Link de download assinado (RF-044-A4): <c>{base}/downloads/data-exports/{export_id}?link={id}&amp;sig={hmac}</c>. Não contém caminho nem
/// segredo de armazenamento; o <c>link</c> é um GUID aleatório (122 bits) gravado no banco com validade e uso único, e a assinatura HMAC
/// (chave derivada, finalidade <c>export-link</c>) impede forjar links sem acesso ao servidor.
/// </summary>
public sealed class DownloadLinks(SecretKeys keys, IOptions<PrivacyOptions> options)
{
    public const string Route = "/v1/downloads/data-exports";
    private readonly byte[] _secret = keys.Derive("export-link");

    public string Sign(Guid exportId, Guid linkId)
    {
        var mac = HMACSHA256.HashData(_secret, Encoding.ASCII.GetBytes($"{exportId:N}.{linkId:N}"));
        return Convert.ToBase64String(mac[..18]).Replace('+', '-').Replace('/', '_');
    }

    public bool Verify(Guid exportId, Guid linkId, string? signature) =>
        signature is { Length: > 0 and <= 64 }
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(exportId, linkId)), Encoding.ASCII.GetBytes(signature));

    public string Build(HttpRequest request, Guid exportId, Guid linkId)
    {
        var baseUrl = options.Value.PublicBaseUrl?.TrimEnd('/') ?? $"{request.Scheme}://{request.Host}/v1";
        return $"{baseUrl}/downloads/data-exports/{exportId}?link={linkId}&sig={Sign(exportId, linkId)}";
    }
}
