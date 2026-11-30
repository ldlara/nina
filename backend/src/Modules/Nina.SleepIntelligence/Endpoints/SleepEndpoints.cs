using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;

namespace Nina.SleepIntelligence.Endpoints;

/// <summary>
/// Endpoints do módulo SleepIntelligence conforme <c>contracts/openapi.yaml</c> 1.0.1 (prefixo <c>/v1</c>; a API interna só é alcançada pelo BFF):
/// <c>GET /babies/{id}/predictions/sleep</c>, <c>GET|PUT|DELETE /babies/{id}/sleep-preferences</c> e <c>GET /reference-data</c>.
/// Autenticação por bearer; vínculo e papel são conferidos no banco a cada requisição (nunca no token).
/// </summary>
public static class SleepEndpoints
{
    private const string AllowedFields = "target_nap_count, bedtime_from, bedtime_to";

    public static IEndpointRouteBuilder MapSleepEndpoints(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/v1").WithTags("Sleep").RequireAuthorization();

        v1.MapGet("/babies/{babyId:guid}/predictions/sleep", async (
            Guid babyId, ClaimsPrincipal user, ISleepPredictionService predictions, IRateLimiter limiter, IOptions<SleepIntelligenceOptions> options, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            Throttle(limiter, $"sleep:read:user:{userId:N}", options.Value.ReadPerUserPerMinute);
            var snapshot = await predictions.GetForUserAsync(userId, babyId, ct);
            return Results.Json(snapshot.Response);
        }).WithName("getSleepPredictions");

        v1.MapGet("/babies/{babyId:guid}/sleep-preferences", async (
            Guid babyId, HttpContext http, ClaimsPrincipal user, SleepPreferencesService preferences, IRateLimiter limiter, IOptions<SleepIntelligenceOptions> options, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            Throttle(limiter, $"sleep:read:user:{userId:N}", options.Value.ReadPerUserPerMinute);
            var dto = await preferences.GetAsync(userId, babyId, ct);
            http.Response.Headers.ETag = ETag(dto.Version);
            return Results.Json(dto);
        }).WithName("getSleepPreferences");

        v1.MapPut("/babies/{babyId:guid}/sleep-preferences", async (
            Guid babyId, HttpContext http, ClaimsPrincipal user, SleepPreferencesService preferences, IRateLimiter limiter, IOptions<SleepIntelligenceOptions> options, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            Throttle(limiter, $"sleep:write:user:{userId:N}", options.Value.WritePerUserPerMinute);
            var desired = await ReadPreferencesAsync(http.Request, ct);
            var dto = await preferences.PutAsync(userId, babyId, desired, ParseIfMatch(http.Request), ct);
            http.Response.Headers.ETag = ETag(dto.Version);
            return Results.Json(dto);
        }).WithName("putSleepPreferences");

        v1.MapDelete("/babies/{babyId:guid}/sleep-preferences", async (
            Guid babyId, ClaimsPrincipal user, SleepPreferencesService preferences, IRateLimiter limiter, IOptions<SleepIntelligenceOptions> options, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            Throttle(limiter, $"sleep:write:user:{userId:N}", options.Value.WritePerUserPerMinute);
            await preferences.ResetAsync(userId, babyId, ct);
            return Results.NoContent();
        }).WithName("resetSleepPreferences");

        v1.MapGet("/reference-data", async (
            HttpContext http, ClaimsPrincipal user, ReferenceDataService reference, IRateLimiter limiter, IOptions<SleepIntelligenceOptions> options, CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            Throttle(limiter, $"sleep:read:user:{userId:N}", options.Value.ReadPerUserPerMinute);
            var document = await reference.GetAsync(ct);
            http.Response.Headers.ETag = document.ETag;
            http.Response.Headers.CacheControl = $"private, max-age={options.Value.ReferenceDataMaxAgeSeconds.ToString(CultureInfo.InvariantCulture)}";
            return MatchesETag(http.Request, document.ETag) ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Json(document.Body);
        }).WithName("getReferenceData");

        return app;
    }

    private static void Throttle(IRateLimiter limiter, string key, int limit)
    {
        var decision = limiter.Consume(key, limit, TimeSpan.FromMinutes(1));
        if (!decision.Allowed)
        {
            throw ProblemException.RateLimited(Math.Max(1, decision.RetryAfterSeconds));
        }
    }

    private static string ETag(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    /// <summary><c>If-None-Match</c> de <c>GET /reference-data</c> (cacheável por ETag): lista de ETags ou <c>*</c>; comparação fraca.</summary>
    private static bool MatchesETag(HttpRequest request, string etag)
    {
        var raw = request.Headers.IfNoneMatch.ToString();
        return raw.Length > 0
            && (raw.Trim() == "*" || raw.Split(',', StringSplitOptions.TrimEntries).Any(t => (t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t) == etag));
    }

    /// <summary><c>If-Match</c> com a <c>version</c> (<c>"3"</c>); ausente ou <c>*</c> = sem pré-condição (PA-12: opcional no MVP).</summary>
    private static long? ParseIfMatch(HttpRequest request)
    {
        var raw = request.Headers.IfMatch.ToString().Trim();
        if (raw.Length == 0 || raw == "*")
        {
            return null;
        }

        if (raw.StartsWith("W/", StringComparison.Ordinal))
        {
            raw = raw[2..];
        }

        return long.TryParse(raw.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? version
            : throw ProblemException.Validation(new FieldError("If-Match", "INVALID_FORMAT"));
    }

    /// <summary>
    /// <c>SleepPreferencesInput</c>: objeto JSON com <c>target_nap_count</c> (inteiro ou nulo) e <c>bedtime_from</c>/<c>bedtime_to</c> (<c>HH:mm</c> ou nulo);
    /// <c>additionalProperties: false</c>. Campo ausente equivale a nulo (o PUT substitui o conjunto). Plausibilidade fica no validador do motor.
    /// </summary>
    private static async Task<SleepPreferences> ReadPreferencesAsync(HttpRequest request, CancellationToken ct)
    {
        var mediaType = request.ContentType?.Split(';', 2)[0].Trim();
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProblemException(StatusCodes.Status415UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE", "Unsupported media type");
        }

        JsonObject body;
        try
        {
            body = await JsonNode.ParseAsync(request.Body, cancellationToken: ct) as JsonObject ?? throw ProblemException.Validation(new FieldError("body", "INVALID_BODY"));
        }
        catch (JsonException)
        {
            throw ProblemException.Validation(new FieldError("body", "INVALID_BODY"));
        }

        var errors = body.Select(p => p.Key).Where(k => k is not ("target_nap_count" or "bedtime_from" or "bedtime_to"))
            .Select(k => new FieldError(k, "UNKNOWN_FIELD", new Dictionary<string, object?> { ["allowed"] = AllowedFields })).ToList();
        var nap = ReadNapCount(body, errors);
        var from = ReadTime(body, "bedtime_from", errors);
        var to = ReadTime(body, "bedtime_to", errors);
        if (errors.Count > 0)
        {
            throw ProblemException.Validation(errors);
        }

        return new SleepPreferences(nap, from, to);
    }

    private static int? ReadNapCount(JsonObject body, List<FieldError> errors)
    {
        if (!body.TryGetPropertyValue("target_nap_count", out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var n))
        {
            return n;
        }

        errors.Add(new FieldError("target_nap_count", "INVALID_TYPE"));
        return null;
    }

    private static TimeOnly? ReadTime(JsonObject body, string field, List<FieldError> errors)
    {
        if (!body.TryGetPropertyValue(field, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && SleepPreferencesValidator.ParseTime(value.GetValue<string>()) is { } time)
        {
            return time;
        }

        errors.Add(new FieldError(field, "INVALID_FORMAT"));
        return null;
    }
}
