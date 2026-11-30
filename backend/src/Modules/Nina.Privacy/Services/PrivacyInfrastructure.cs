using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Nina.Privacy.Persistence;
using Nina.SharedKernel.Data;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;
using Npgsql;

namespace Nina.Privacy.Services;

/// <summary>Constantes de contrato do módulo.</summary>
internal static class PrivacyContract
{
    public const string PrivacyRequestPath = "/me/privacy-requests";
    public const string OwnedData = "OWNED_DATA";
    public const string PersonalOnly = "PERSONAL_ONLY";
    public const string Json = "JSON";
    public const string Csv = "CSV";
    public const string Anonymization = "ANONYMIZATION";
    public const string Access = "ACCESS";
    public const string Export = "EXPORT";
    public const string Correction = "CORRECTION";

    public static readonly string[] RequestTypes = [Access, Correction, Export, Anonymization];

    /// <summary>Quem não é Owner ativo exerce os direitos pelo caminho separado de requisições (ADR-0010 item 3).</summary>
    public static ProblemException NotOwner() =>
        new(StatusCodes.Status403Forbidden, "FORBIDDEN_ROLE", "Only an active Owner of a baby can delete the account")
        {
            Extensions = new Dictionary<string, object?> { ["privacy_request_path"] = PrivacyRequestPath },
        };
}

/// <summary>Tradução de erros de negócio do banco (SQLSTATE <c>NN*</c> da migração 0001) para RFC 7807, sem repassar o texto do banco.</summary>
internal static class PrivacyErrors
{
    public static ProblemException? Map(PostgresException ex) => ex.SqlState switch
    {
        "NN007" => ProblemException.Conflict("OWNER_DECISION_REQUIRED", "Decide the destination of shared babies"),
        "NN011" => ProblemException.Conflict("DELETION_NOT_CANCELLABLE", "The grace window has ended"),
        "NN012" => PrivacyContract.NotOwner(),
        "NN013" => ProblemException.Conflict("ACCOUNT_DELETION_REQUIRED", "Owners delete the account through /me/deletion-request"),
        "NN014" => ProblemException.Unauthorized("REAUTH_REQUIRED", "Reauthentication required"),
        "NN015" or "NN059" or PostgresErrorCodes.InsufficientPrivilege => ProblemException.NotFound(),
        PostgresErrorCodes.UniqueViolation when ex.ConstraintName == "account_deletion_open_uq" =>
            ProblemException.Conflict("DELETION_REQUEST_OPEN", "An account deletion request is already open"),
        PostgresErrorCodes.UniqueViolation when ex.ConstraintName == "privacy_request_open_uq" =>
            ProblemException.Conflict("PRIVACY_REQUEST_OPEN", "A request of this type is already open"),
        _ => null,
    };
}

/// <summary>Executa o trabalho numa transação com contexto de RLS e converte erros de negócio do banco em <see cref="ProblemException"/>.</summary>
public sealed class PrivacyDb(NinaDb db)
{
    public async Task<T> RunAsync<T>(Guid userId, Func<DbTx, Task<T>> work, CancellationToken cancellationToken)
    {
        try
        {
            return await db.InTransactionAsync(userId, work, cancellationToken);
        }
        catch (PostgresException ex) when (PrivacyErrors.Map(ex) is { } problem)
        {
            throw problem;
        }
    }

    public Task RunAsync(Guid userId, Func<DbTx, Task> work, CancellationToken cancellationToken) =>
        RunAsync<bool>(userId, async tx =>
        {
            await work(tx);
            return true;
        }, cancellationToken);

    /// <summary>Sem contexto de usuário (rota pública do link de download: a posse do link assinado é a credencial).</summary>
    public Task<T> RunAnonymousAsync<T>(Func<DbTx, Task<T>> work, CancellationToken cancellationToken) =>
        db.InTransactionAsync(null, work, cancellationToken);
}

/// <summary>Limites de taxa do módulo (SEC-040): sempre por usuário (e por IP na rota pública do link); excesso gera <c>429</c> + <c>Retry-After</c>.</summary>
public sealed class PrivacyRateGate(IRateLimiter limiter, IOptions<PrivacyOptions> options, IRequestContext request)
{
    private PrivacyRateLimits Limits => options.Value.RateLimits;

    public void General(Guid userId) =>
        Enforce($"privacy:any:{userId:N}", Limits.RequestsPerUserPerMinute, TimeSpan.FromMinutes(1));

    public void ExportRequest(Guid userId) =>
        Enforce($"privacy:export:{userId:N}", Limits.ExportsPerUserPerDay, TimeSpan.FromDays(1));

    public void DownloadLink(Guid userId, Guid exportId) =>
        Enforce($"privacy:link:{userId:N}:{exportId:N}", Limits.DownloadLinksPerExportPerDay, TimeSpan.FromDays(1));

    public void Sensitive(Guid userId) =>
        Enforce($"privacy:sensitive:{userId:N}", Limits.SensitivePerUserPerHour, TimeSpan.FromHours(1));

    public void Download()
    {
        if (request.ClientIp is { } ip)
        {
            Enforce($"privacy:download:ip:{ip}", Limits.DownloadsPerIpPerMinute, TimeSpan.FromMinutes(1));
        }
    }

    private void Enforce(string key, int limit, TimeSpan window)
    {
        var decision = limiter.Consume(key, limit, window);
        if (!decision.Allowed)
        {
            throw ProblemException.RateLimited(Math.Max(1, decision.RetryAfterSeconds));
        }
    }
}

/// <summary>
/// <c>Idempotency-Key</c> (AD-10): guarda por 24 h a resposta de sucesso por (usuário, operação, chave). Mesmo corpo: repete a resposta com
/// <c>Idempotent-Replayed: true</c>; corpo diferente: <c>422 IDEMPOTENCY_KEY_REUSE</c>. Execuções com a mesma chave são serializadas.
/// LIMITAÇÃO: memória por instância (o banco não tem tabela de idempotência); com várias réplicas use armazenamento compartilhado.
/// </summary>
public sealed class PrivacyIdempotency(TimeProvider time, IOptions<PrivacyOptions> options, IOptions<JsonOptions> json)
{
    private const int MaxEntries = 20_000;
    private const int Stripes = 64;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, Stripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private sealed record Entry(string Fingerprint, int Status, string Body, DateTimeOffset At);

    private TimeSpan Retention => TimeSpan.FromHours(Math.Max(1, options.Value.IdempotencyRetentionHours));

    public static string Fingerprint(string scope, params object?[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope + "|" + JsonSerializer.Serialize(parts, NinaJson.Options))));

    public async Task<IResult> ExecuteAsync(
        HttpContext context, Guid userId, string operation, string fingerprint, Func<Task<(int Status, object Body)>> action)
    {
        var raw = context.Request.Headers["Idempotency-Key"].ToString();
        if (raw.Length == 0)
        {
            var (status, body) = await action();
            return Results.Json(body, json.Value.SerializerOptions, statusCode: status);
        }

        if (!Guid.TryParse(raw, out var keyGuid))
        {
            throw ProblemException.Validation(new FieldError("Idempotency-Key", "INVALID_FORMAT"));
        }

        var key = $"{userId:N}:{operation}:{keyGuid:N}";
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % Stripes];
        await gate.WaitAsync(context.RequestAborted);
        try
        {
            var now = time.GetUtcNow();
            if (_entries.TryGetValue(key, out var existing) && now - existing.At < Retention)
            {
                if (existing.Fingerprint != fingerprint)
                {
                    throw new ProblemException(StatusCodes.Status422UnprocessableEntity, "IDEMPOTENCY_KEY_REUSE", "Idempotency key reused with a different payload");
                }

                context.Response.Headers["Idempotent-Replayed"] = "true";
                return Results.Text(existing.Body, "application/json", Encoding.UTF8, existing.Status);
            }

            var (status, body) = await action();
            var text = JsonSerializer.Serialize(body, json.Value.SerializerOptions);
            Store(key, new Entry(fingerprint, status, text, now), now);
            context.Response.Headers["Idempotent-Replayed"] = "false";
            return Results.Text(text, "application/json", Encoding.UTF8, status);
        }
        finally
        {
            gate.Release();
        }
    }

    private void Store(string key, Entry entry, DateTimeOffset now)
    {
        if (_entries.Count >= MaxEntries)
        {
            foreach (var (k, v) in _entries.Where(e => now - e.Value.At >= Retention).ToList())
            {
                _entries.TryRemove(k, out _);
            }

            if (_entries.Count >= MaxEntries)
            {
                foreach (var k in _entries.OrderBy(e => e.Value.At).Take(MaxEntries / 10).Select(e => e.Key).ToList())
                {
                    _entries.TryRemove(k, out _);
                }
            }
        }

        _entries[key] = entry;
    }
}

/// <summary>Token de página opaco e assinado (HMAC), amarrado ao usuário e ao recurso: um token de outra lista, usuário ou bebê é recusado (400).</summary>
public sealed class PageTokens(SecretKeys keys)
{
    public const int MaxLength = 512;

    private readonly byte[] _secret = keys.Derive("privacy-page-token");

    public sealed record Cursor(string Kind, Guid Owner, Guid Scope, long Number, Guid Id);

    public string Seal(Cursor cursor)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(cursor);
        return Base64Url(body) + "." + Base64Url(HMACSHA256.HashData(_secret, body)[..16]);
    }

    /// <summary>Abre o token; <c>null</c> = ausente. Token inválido, adulterado ou de outro contexto: <c>400 VALIDATION_FAILED</c> (<c>page_token</c>).</summary>
    public Cursor? Open(string? token, string kind, Guid owner, Guid scope)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        var cursor = TryOpen(token);
        if (cursor is null || cursor.Kind != kind || cursor.Owner != owner || cursor.Scope != scope)
        {
            throw ProblemException.Validation(new FieldError("page_token", "INVALID_VALUE"));
        }

        return cursor;
    }

    private Cursor? TryOpen(string token)
    {
        try
        {
            var parts = token.Length <= MaxLength ? token.Split('.') : [];
            if (parts.Length != 2)
            {
                return null;
            }

            var body = FromBase64Url(parts[0]);
            var expected = Base64Url(HMACSHA256.HashData(_secret, body)[..16]);
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[1]))
                ? JsonSerializer.Deserialize<Cursor>(body)
                : null;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '='));
    }

    /// <summary>Limite do contrato (1..100, padrão 50). Valor inválido: <c>400</c>.</summary>
    public static int ParseLimit(int? limit) =>
        limit is null ? 50 : limit is >= 1 and <= 100 ? limit.Value : throw ProblemException.Validation(new FieldError("limit", "OUT_OF_RANGE"));
}
