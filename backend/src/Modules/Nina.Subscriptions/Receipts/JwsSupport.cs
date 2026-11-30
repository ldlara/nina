using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Nina.Subscriptions.Receipts;

/// <summary>
/// Utilitários de JWS/JWT para as integrações com as lojas. Verificação: cadeia <c>x5c</c> do cabeçalho validada contra uma raiz
/// configurada (nunca contra o repositório de confiança do sistema) e assinatura ES256 pela folha. Não testado contra as lojas reais.
/// </summary>
internal static class JwsSupport
{
    public static string Encode(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));

    public static string SignEs256(string headerJson, string payloadJson, ECDsa key)
    {
        var input = Encode(headerJson) + "." + Encode(payloadJson);
        var sig = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + Base64UrlEncoder.Encode(sig);
    }

    public static string SignRs256(string headerJson, string payloadJson, RSA key)
    {
        var input = Encode(headerJson) + "." + Encode(payloadJson);
        var sig = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return input + "." + Base64UrlEncoder.Encode(sig);
    }

    /// <summary>Verifica o JWS ES256 assinado pela cadeia <c>x5c</c> ancorada em <paramref name="root"/> e devolve o payload.</summary>
    public static JsonDocument VerifyApple(string jws, X509Certificate2 root)
    {
        var parts = jws.Split('.');
        if (parts.Length != 3)
        {
            throw new ReceiptInvalidException("jws_format");
        }

        try
        {
            using var header = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "ES256")
            {
                throw new ReceiptInvalidException("jws_alg");
            }

            var chain = header.RootElement.GetProperty("x5c").EnumerateArray()
                .Select(e => X509CertificateLoader.LoadCertificate(Convert.FromBase64String(e.GetString()!))).ToList();
            try
            {
                RequireSignedByChain(chain, root, parts);
            }
            finally
            {
                chain.ForEach(c => c.Dispose());
            }

            return JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[1]));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or CryptographicException)
        {
            throw new ReceiptInvalidException("jws_malformed");
        }
    }

    private static void RequireSignedByChain(List<X509Certificate2> chain, X509Certificate2 root, string[] parts)
    {
        if (chain.Count < 2 || !ChainIsTrusted(chain, root))
        {
            throw new ReceiptInvalidException("jws_chain");
        }

        using var leafKey = chain[0].GetECDsaPublicKey() ?? throw new ReceiptInvalidException("jws_key");
        var signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        if (!leafKey.VerifyData(signed, Base64UrlEncoder.DecodeBytes(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        {
            throw new ReceiptInvalidException("jws_signature");
        }
    }

    private static bool ChainIsTrusted(List<X509Certificate2> chain, X509Certificate2 root)
    {
        using var validator = new X509Chain();
        validator.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        validator.ChainPolicy.CustomTrustStore.Add(root);
        validator.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        foreach (var intermediate in chain.Skip(1))
        {
            validator.ChainPolicy.ExtraStore.Add(intermediate);
        }

        return validator.Build(chain[0]);
    }
}
