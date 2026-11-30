using System.Security.Claims;
using Nina.Privacy.Contracts;
using Nina.Privacy.Persistence;
using Nina.Privacy.Worker;
using Nina.SharedKernel.Data;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Services;

/// <summary>
/// Requisições de privacidade do titular (ADR-0010 item 3): caminho separado da exclusão de conta, sobre os PRÓPRIOS dados pessoais, sem apagar
/// dados de bebê. Abertura e cancelamento só pelas funções do banco (<c>open_privacy_request</c>/<c>cancel_privacy_request</c>), que exigem
/// reautenticação comprovada, auditam e fixam prazo (<c>due_at</c>) e janela (<c>scheduled_for</c>, só em <c>ANONYMIZATION</c>).
/// </summary>
public sealed class PrivacyRequestService(
    PrivacyDb db, PrivacyRateGate gate, PageTokens pages, SecretKeys keys, IReauthVerifier reauth, IBackgroundWork background, PrivacyJobs jobs)
{
    private const string PageKind = "privacy-requests";

    public async Task<PrivacyRequestPageDto> ListAsync(Guid userId, int? limit, string? pageToken, CancellationToken ct)
    {
        gate.General(userId);
        var take = PageTokens.ParseLimit(limit);
        var cursor = pages.Open(pageToken, PageKind, userId, Guid.Empty);
        var rows = await db.RunAsync(userId, tx =>
            PrivacyStore.ListPrivacyRequestsAsync(tx, userId, take + 1, cursor is null ? null : new DateTimeOffset(cursor.Number, TimeSpan.Zero), cursor?.Id), ct);
        var page = rows.Take(take).ToList();
        var next = rows.Count > take
            ? pages.Seal(new PageTokens.Cursor(PageKind, userId, Guid.Empty, page[^1].RequestedAt.UtcTicks, page[^1].Id))
            : null;
        return new PrivacyRequestPageDto([.. page.Select(ToDto)], new PageInfoDto(next is not null, next));
    }

    public async Task<PrivacyRequestDto> GetAsync(Guid userId, Guid id, CancellationToken ct)
    {
        gate.General(userId);
        var row = await db.RunAsync(userId, tx => PrivacyStore.GetPrivacyRequestAsync(tx, userId, id), ct);
        return row is null ? throw ProblemException.NotFound() : ToDto(row);
    }

    public async Task<PrivacyRequestDto> CreateAsync(ClaimsPrincipal user, PrivacyRequestCreateDto? body, string? reauthToken, CancellationToken ct)
    {
        var userId = user.RequireUserId();
        gate.General(userId);
        gate.Sensitive(userId);
        var input = Validate(body);
        await db.RunAsync(userId, tx => CheckPreconditionsAsync(tx, userId, input.Type), ct);

        var proof = await reauth.RequireAsync(user, reauthToken, ReauthScopes.PrivacyRequest, ct);
        var jtiHash = keys.Hmac("reauth-jti", proof.Jti);
        var (row, exportId) = await db.RunAsync(userId, async tx =>
        {
            var id = await PrivacyStore.OpenPrivacyRequestAsync(tx, input.Type, jtiHash, input.Note);
            Guid? export = null;
            if (input.Type is PrivacyContract.Access or PrivacyContract.Export)
            {
                // ACCESS/EXPORT geram um DataExport PERSONAL_ONLY (sem dados de bebê) ligado ao pedido; o worker o produz e encerra o pedido.
                export = Guid.NewGuid();
                await PrivacyStore.InsertExportAsync(tx, userId, export.Value, [], id);
            }

            return (await PrivacyStore.GetPrivacyRequestAsync(tx, userId, id) ?? throw ProblemException.NotFound(), export);
        }, ct);

        if (exportId is { } toProcess)
        {
            background.Enqueue(token => jobs.ProcessExportAsync(toProcess, token));
        }

        return ToDto(row);
    }

    public async Task CancelAsync(Guid userId, Guid id, CancellationToken ct)
    {
        gate.General(userId);
        gate.Sensitive(userId);
        await db.RunAsync(userId, async tx =>
        {
            var row = await PrivacyStore.GetPrivacyRequestAsync(tx, userId, id) ?? throw ProblemException.NotFound();
            var cancellable = row.Status == "REQUESTED" || (row.Status == "SCHEDULED" && !row.ScheduledPassed);
            if (!cancellable)
            {
                throw ProblemException.Conflict("PRIVACY_REQUEST_NOT_CANCELLABLE", "The request can no longer be cancelled");
            }

            await PrivacyStore.CancelPrivacyRequestAsync(tx, id);
        }, ct);
    }

    // ---------------------------------------------------------------- regras

    private sealed record Input(string Type, string? Note);

    private static Input Validate(PrivacyRequestCreateDto? body)
    {
        var errors = new List<FieldError>();
        var type = body?.Type;
        if (type is null)
        {
            errors.Add(new FieldError("type", "REQUIRED"));
        }
        else if (!PrivacyContract.RequestTypes.Contains(type))
        {
            errors.Add(new FieldError("type", "UNSUPPORTED_VALUE"));
        }

        if (type == PrivacyContract.Anonymization && body?.Confirm != true)
        {
            errors.Add(new FieldError("confirm", "REQUIRED"));
        }

        if (body?.Format is { } format && format != PrivacyContract.Json)
        {
            errors.Add(new FieldError("format", format == PrivacyContract.Csv ? "UNSUPPORTED_FORMAT" : "UNSUPPORTED_VALUE"));
        }

        if (body?.Note is { } note && (note.Length > 1000 || note.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
        {
            errors.Add(new FieldError("note", note.Length > 1000 ? "TOO_LONG" : "INVALID_FORMAT"));
        }

        return errors.Count > 0 ? throw ProblemException.Validation(errors) : new Input(type!, body?.Note);
    }

    /// <summary>Antes de consumir a reautenticação: Owner ativo não anonimiza (usa a exclusão de conta) e não pode haver pedido aberto do mesmo tipo.</summary>
    private static async Task CheckPreconditionsAsync(DbTx tx, Guid userId, string type)
    {
        if (type == PrivacyContract.Anonymization && (await PrivacyStore.OwnedBabiesAsync(tx, userId)).Count > 0)
        {
            throw ProblemException.Conflict("ACCOUNT_DELETION_REQUIRED", "Owners delete the account through /me/deletion-request");
        }

        if (await PrivacyStore.HasOpenPrivacyRequestAsync(tx, userId, type))
        {
            throw ProblemException.Conflict("PRIVACY_REQUEST_OPEN", "A request of this type is already open");
        }
    }

    internal static PrivacyRequestDto ToDto(PrivacyRow r) => new(
        r.Id, r.Type, r.Status, r.RequestedAt,
        r.RequestedAt,   // confirmação de recebimento: o 202 devolvido na criação (o aviso por e-mail é enfileirado no outbox pelo banco)
        r.DueAt, r.ScheduledFor, r.CompletedAt, r.DataExportId, r.Status == "REJECTED" ? r.ClosedReason : null);
}
