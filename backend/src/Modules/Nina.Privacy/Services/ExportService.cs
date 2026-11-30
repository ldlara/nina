using System.Security.Claims;
using Microsoft.Extensions.Options;
using Nina.Privacy.Contracts;
using Nina.Privacy.Export;
using Nina.Privacy.Persistence;
using Nina.Privacy.Worker;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Services;

/// <summary>Exportação de dados (RF-044, LGPD art. 18, V): pedido assíncrono, consulta e link de download curto e de uso único.</summary>
public sealed class ExportService(
    PrivacyDb db,
    PrivacyRateGate gate,
    PageTokens pages,
    IReauthVerifier reauth,
    DownloadLinks links,
    IBackgroundWork background,
    PrivacyJobs jobs,
    IOptions<PrivacyOptions> options,
    Nina.SharedKernel.Audit.AuditLog audit)
{
    private const string PageKind = "exports";

    public async Task<DataExportPageDto> ListAsync(Guid userId, int? limit, string? pageToken, CancellationToken ct)
    {
        gate.General(userId);
        var take = PageTokens.ParseLimit(limit);
        var cursor = pages.Open(pageToken, PageKind, userId, Guid.Empty);
        var rows = await db.RunAsync(userId, tx =>
            PrivacyStore.ListExportsAsync(tx, userId, take + 1, cursor is null ? null : new DateTimeOffset(cursor.Number, TimeSpan.Zero), cursor?.Id), ct);
        var page = rows.Take(take).ToList();
        var next = rows.Count > take
            ? pages.Seal(new PageTokens.Cursor(PageKind, userId, Guid.Empty, page[^1].RequestedAt.UtcTicks, page[^1].Id))
            : null;
        return new DataExportPageDto([.. page.Select(ToDto)], new PageInfoDto(next is not null, next));
    }

    public async Task<DataExportDto> GetAsync(Guid userId, Guid exportId, CancellationToken ct)
    {
        gate.General(userId);
        var row = await db.RunAsync(userId, tx => PrivacyStore.GetExportAsync(tx, userId, exportId), ct);
        return row is null ? throw ProblemException.NotFound() : ToDto(row);
    }

    /// <summary>
    /// Pedido de exportação. <c>OWNED_DATA</c> exige ser Owner ativo (e só dos bebês que ele possui; bebê alheio = 404 uniforme);
    /// quem não é Owner recebe sempre <c>PERSONAL_ONLY</c>. <c>X-Reauth-Token</c> é opcional na solicitação (contrato 1.0.1): se vier, é validado e consumido.
    /// </summary>
    public async Task<DataExportDto> RequestAsync(
        ClaimsPrincipal user, DataExportRequestDto? body, string? reauthToken, CancellationToken ct)
    {
        var userId = user.RequireUserId();
        gate.General(userId);
        var (scope, requestedBabies) = (ParseScope(body?.Scope), body?.BabyIds);
        ParseFormat(body?.Format);
        if (requestedBabies is { Count: > 50 })
        {
            throw ProblemException.Validation(new FieldError("baby_ids", "TOO_MANY"));
        }

        gate.ExportRequest(userId);
        var babies = await db.RunAsync(userId, tx => ResolveBabiesAsync(tx, userId, scope, requestedBabies), ct);
        if (!string.IsNullOrEmpty(reauthToken))
        {
            await reauth.RequireAsync(user, reauthToken, ReauthScopes.DataExportRequest, ct);
        }

        var exportId = Guid.NewGuid();
        var requestedAt = await db.RunAsync(userId, async tx =>
        {
            var at = await PrivacyStore.InsertExportAsync(tx, userId, exportId, babies, null);
            await audit.AppendAsync(tx, new Nina.SharedKernel.Audit.AuditEntry("data_export.requested", userId, "EXPORT", exportId));
            return at;
        }, ct);

        background.Enqueue(token => jobs.ProcessExportAsync(exportId, token));
        return new DataExportDto(exportId, "REQUESTED", requestedAt, null, null, null, PrivacyContract.Json, babies.Count > 0 ? PrivacyContract.OwnedData : PrivacyContract.PersonalOnly);
    }

    /// <summary>
    /// Link de download (RF-044-A4): reautenticação <c>DATA_EXPORT_DOWNLOAD</c> (uso único), arquivo pronto e do próprio usuário. O link vale
    /// poucos minutos e um único uso; gerar outro invalida o anterior. A URL não contém caminho nem segredo de armazenamento.
    /// </summary>
    public async Task<DownloadLinkDto> CreateDownloadLinkAsync(
        ClaimsPrincipal user, Guid exportId, string? reauthToken, HttpRequest request, CancellationToken ct)
    {
        var userId = user.RequireUserId();
        gate.General(userId);
        var row = await db.RunAsync(userId, tx => PrivacyStore.GetExportAsync(tx, userId, exportId), ct) ?? throw ProblemException.NotFound();
        gate.DownloadLink(userId, exportId);
        if (row.Status != "READY")
        {
            throw ProblemException.Conflict(row.Status is "REQUESTED" or "PROCESSING" ? "EXPORT_NOT_READY" : "EXPORT_UNAVAILABLE", "The export is not available for download");
        }

        await reauth.RequireAsync(user, reauthToken, ReauthScopes.DataExportDownload, ct);
        var linkId = Guid.NewGuid();
        var expires = await db.RunAsync(userId, tx => PrivacyStore.IssueDownloadLinkAsync(tx, exportId, linkId, options.Value.DownloadLinkTtlSeconds), ct)
                      ?? throw ProblemException.Conflict("EXPORT_UNAVAILABLE", "The export is not available for download");
        return new DownloadLinkDto(links.Build(request, exportId, linkId), expires);
    }

    /// <summary>Entrega o arquivo de um link assinado (rota pública; a posse do link é a credencial). Qualquer falha é um 404 uniforme.</summary>
    public async Task<byte[]> ReadByLinkAsync(Guid exportId, Guid linkId, string? signature, IExportStore store, CancellationToken ct)
    {
        gate.Download();
        if (!links.Verify(exportId, linkId, signature))
        {
            throw ProblemException.NotFound();
        }

        var fileRef = await db.RunAnonymousAsync(tx => PrivacyStore.ConsumeDownloadLinkAsync(tx, exportId, linkId), ct);
        if (fileRef is null || !ExportKeys.IsValid(fileRef))
        {
            throw ProblemException.NotFound();
        }

        return await store.ReadAsync(fileRef, ct) ?? throw ProblemException.NotFound();
    }

    internal static async Task<List<Guid>> ResolveBabiesAsync(
        Nina.SharedKernel.Data.DbTx tx, Guid userId, string? scope, IReadOnlyList<Guid>? requested)
    {
        var owned = await PrivacyStore.OwnedBabiesAsync(tx, userId);
        if (scope == PrivacyContract.PersonalOnly)
        {
            return [];
        }

        if (scope == PrivacyContract.OwnedData && owned.Count == 0)
        {
            throw PrivacyContract.NotOwner();
        }

        if (requested is not { Count: > 0 })
        {
            return owned;   // omitido = todos os bebês de que é Owner (quem não é Owner: nenhum = PERSONAL_ONLY)
        }

        var chosen = requested.Distinct().ToList();
        return chosen.TrueForAll(owned.Contains) ? chosen : throw ProblemException.NotFound();   // bebê alheio/inexistente: 404 uniforme
    }

    internal static string? ParseScope(string? scope) => scope switch
    {
        null => null,
        PrivacyContract.OwnedData or PrivacyContract.PersonalOnly => scope,
        _ => throw ProblemException.Validation(new FieldError("scope", "UNSUPPORTED_VALUE")),
    };

    /// <summary>Só JSON (formato aberto). <c>CSV</c> está no enum do contrato mas o formato final é a decisão D-32 (em aberto): recusado com código estável.</summary>
    internal static void ParseFormat(string? format)
    {
        if (format is null or PrivacyContract.Json)
        {
            return;
        }

        throw ProblemException.Validation(new FieldError("format", format == PrivacyContract.Csv ? "UNSUPPORTED_FORMAT" : "UNSUPPORTED_VALUE"));
    }

    internal static DataExportDto ToDto(ExportRow r) => new(
        r.Id, r.Status, r.RequestedAt, r.Status == "READY" ? r.CompletedAt : null, r.ExpiresAt, r.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
        PrivacyContract.Json, r.BabyCount > 0 ? PrivacyContract.OwnedData : PrivacyContract.PersonalOnly);
}
