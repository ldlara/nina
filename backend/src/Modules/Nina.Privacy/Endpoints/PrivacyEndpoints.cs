using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Nina.Privacy.Contracts;
using Nina.Privacy.Export;
using Nina.Privacy.Services;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Endpoints;

/// <summary>
/// Endpoints do módulo Privacy conforme <c>contracts/openapi.yaml</c> v1.0.1 (prefixo <c>/v1</c>; a API interna só é alcançada pelo BFF): exportação
/// de dados, exclusão de conta, requisições de privacidade e auditoria. A rota pública <c>GET /v1/downloads/data-exports/{id}</c> NÃO consta do
/// contrato: serve só o <c>FileSystemExportStore</c> (o link devolvido por <c>download-links</c> aponta para ela); com bucket/KMS o link é do próprio storage.
/// </summary>
public static class PrivacyEndpoints
{
    private const string ReauthHeader = "X-Reauth-Token";

    public static IEndpointRouteBuilder MapPrivacyEndpoints(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/v1");
        var secured = v1.MapGroup(string.Empty).RequireAuthorization();
        MapExports(secured.MapGroup("/me/data-exports").WithTags("Privacy"));
        MapDeletion(secured.MapGroup("/me/deletion-request").WithTags("Privacy"));
        MapPrivacyRequests(secured.MapGroup("/me/privacy-requests").WithTags("Privacy"));
        MapAudit(secured);
        MapDownload(v1.MapGroup("/downloads").AllowAnonymous().WithTags("Privacy"));
        return app;
    }

    private static void MapExports(RouteGroupBuilder exports)
    {
        exports.MapGet(string.Empty, async (
            [FromQuery] int? limit, [FromQuery(Name = "page_token")] string? pageToken, ClaimsPrincipal user, ExportService s, CancellationToken ct) =>
            TypedResults.Json(await s.ListAsync(user.RequireUserId(), limit, pageToken, ct)));

        exports.MapPost(string.Empty, async (
            [FromBody] DataExportRequestDto? body,
            [FromHeader(Name = ReauthHeader)] string? reauth,
            HttpContext http,
            ClaimsPrincipal user,
            ExportService s,
            PrivacyIdempotency idempotency,
            CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            return await idempotency.ExecuteAsync(
                http, userId, "export.request", PrivacyIdempotency.Fingerprint("export.request", body),
                async () =>
                {
                    var export = await s.RequestAsync(user, body, reauth, ct);
                    http.Response.Headers.Location = $"/v1/me/data-exports/{export.Id}";
                    return (StatusCodes.Status202Accepted, export);
                });
        });

        exports.MapGet("/{exportId:guid}", async (Guid exportId, ClaimsPrincipal user, ExportService s, CancellationToken ct) =>
            TypedResults.Json(await s.GetAsync(user.RequireUserId(), exportId, ct)));

        exports.MapPost("/{exportId:guid}/download-links", async (
            Guid exportId, [FromHeader(Name = ReauthHeader)] string? reauth, HttpContext http, ClaimsPrincipal user, ExportService s, CancellationToken ct) =>
            Results.Json(await s.CreateDownloadLinkAsync(user, exportId, reauth, http.Request, ct), statusCode: StatusCodes.Status201Created));
    }

    private static void MapDeletion(RouteGroupBuilder deletion)
    {
        deletion.MapGet(string.Empty, async (ClaimsPrincipal user, DeletionService s, CancellationToken ct) =>
            TypedResults.Json(await s.GetAsync(user.RequireUserId(), ct)));

        deletion.MapPost(string.Empty, async (
            [FromBody] AccountDeletionRequestDto? body,
            [FromHeader(Name = ReauthHeader)] string? reauth,
            HttpContext http,
            ClaimsPrincipal user,
            DeletionService s,
            PrivacyIdempotency idempotency,
            CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            return await idempotency.ExecuteAsync(
                http, userId, "deletion.request", PrivacyIdempotency.Fingerprint("deletion.request", body),
                async () => (StatusCodes.Status202Accepted, await s.RequestAsync(user, body, reauth, ct)));
        });

        deletion.MapDelete(string.Empty, async (ClaimsPrincipal user, DeletionService s, CancellationToken ct) =>
        {
            await s.CancelAsync(user.RequireUserId(), ct);
            return Results.NoContent();
        });
    }

    private static void MapPrivacyRequests(RouteGroupBuilder requests)
    {
        requests.MapGet(string.Empty, async (
            [FromQuery] int? limit, [FromQuery(Name = "page_token")] string? pageToken, ClaimsPrincipal user, PrivacyRequestService s, CancellationToken ct) =>
            TypedResults.Json(await s.ListAsync(user.RequireUserId(), limit, pageToken, ct)));

        requests.MapPost(string.Empty, async (
            [FromBody] PrivacyRequestCreateDto? body,
            [FromHeader(Name = ReauthHeader)] string? reauth,
            HttpContext http,
            ClaimsPrincipal user,
            PrivacyRequestService s,
            PrivacyIdempotency idempotency,
            CancellationToken ct) =>
        {
            var userId = user.RequireUserId();
            return await idempotency.ExecuteAsync(
                http, userId, "privacy-request.create", PrivacyIdempotency.Fingerprint("privacy-request.create", body),
                async () =>
                {
                    var created = await s.CreateAsync(user, body, reauth, ct);
                    http.Response.Headers.Location = $"/v1/me/privacy-requests/{created.Id}";
                    return (StatusCodes.Status202Accepted, created);
                });
        });

        requests.MapGet("/{requestId:guid}", async (Guid requestId, ClaimsPrincipal user, PrivacyRequestService s, CancellationToken ct) =>
            TypedResults.Json(await s.GetAsync(user.RequireUserId(), requestId, ct)));

        requests.MapDelete("/{requestId:guid}", async (Guid requestId, ClaimsPrincipal user, PrivacyRequestService s, CancellationToken ct) =>
        {
            await s.CancelAsync(user.RequireUserId(), requestId, ct);
            return Results.NoContent();
        });
    }

    private static void MapAudit(RouteGroupBuilder secured)
    {
        secured.MapGet("/me/audit-events", async (
            [FromQuery] int? limit, [FromQuery(Name = "page_token")] string? pageToken, ClaimsPrincipal user, AuditService s, CancellationToken ct) =>
            TypedResults.Json(await s.ListMineAsync(user.RequireUserId(), limit, pageToken, ct))).WithTags("Privacy");

        secured.MapGet("/babies/{babyId:guid}/audit-events", async (
            Guid babyId, [FromQuery] int? limit, [FromQuery(Name = "page_token")] string? pageToken, ClaimsPrincipal user, AuditService s, CancellationToken ct) =>
            TypedResults.Json(await s.ListBabyAsync(user.RequireUserId(), babyId, limit, pageToken, ct))).WithTags("Privacy");
    }

    private static void MapDownload(RouteGroupBuilder downloads)
    {
        downloads.MapGet("/data-exports/{exportId:guid}", async (
            Guid exportId, [FromQuery] Guid? link, [FromQuery] string? sig, HttpContext http, ExportService s, IExportStore store, CancellationToken ct) =>
        {
            var content = await s.ReadByLinkAsync(exportId, link ?? Guid.Empty, sig, store, ct);
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"nina-export-{exportId:N}.json\"";
            return Results.File(content, "application/json");
        });
    }
}
