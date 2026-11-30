using System.Security.Claims;
using Nina.Privacy.Contracts;
using Nina.Privacy.Persistence;
using Nina.SharedKernel.Data;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Services;

/// <summary>
/// Exclusão de conta (RF-045, ADR-0008/0010): só o Owner ativo de um bebê; cascata por padrão (flag <c>privacy.owner_deletion_policy</c>); janela de
/// arrependimento de <c>privacy.deletion_grace_days</c> (7) calculada e congelada PELO BANCO; execução só pelo worker depois de <c>scheduled_for</c>.
/// </summary>
public sealed class DeletionService(PrivacyDb db, PrivacyRateGate gate, SecretKeys keys, IReauthVerifier reauth)
{
    private static readonly string[] ScheduledEvents = ["ACCOUNT_DELETION_SCHEDULED", "SHARED_BABY_DELETION_SCHEDULED"];
    private static readonly string[] CompletedEvents = ["ACCOUNT_DELETION_COMPLETED", "SHARED_BABY_DELETED"];

    public async Task<AccountDeletionDto> GetAsync(Guid userId, CancellationToken ct)
    {
        gate.General(userId);
        return await db.RunAsync(userId, async tx =>
        {
            var row = await PrivacyStore.GetLatestDeletionAsync(tx, userId) ?? throw ProblemException.NotFound();
            return await ToDtoAsync(tx, userId, row);
        }, ct);
    }

    public async Task<AccountDeletionDto> RequestAsync(
        ClaimsPrincipal user, AccountDeletionRequestDto? body, string? reauthToken, CancellationToken ct)
    {
        var userId = user.RequireUserId();
        gate.General(userId);
        gate.Sensitive(userId);
        Validate(body);
        await db.RunAsync(userId, tx => CheckPreconditionsAsync(tx, userId, body!), ct);

        var proof = await reauth.RequireAsync(user, reauthToken, ReauthScopes.AccountDelete, ct);
        var jtiHash = keys.Hmac("reauth-jti", proof.Jti);   // mesma derivação de Identity.ReauthService (livro-razão de reauth)
        return await db.RunAsync(userId, async tx =>
        {
            var id = await PrivacyStore.RequestDeletionAsync(tx, jtiHash);
            await PrivacyStore.RevokeAllSessionsAsync(tx, userId);   // contrato: encerra todas as sessões; o login volta para cancelar
            var row = await PrivacyStore.GetDeletionAsync(tx, userId, id) ?? throw ProblemException.NotFound();
            return await ToDtoAsync(tx, userId, row);
        }, ct);
    }

    public async Task CancelAsync(Guid userId, CancellationToken ct)
    {
        gate.General(userId);
        gate.Sensitive(userId);
        var cancelled = await db.RunAsync(userId, tx => PrivacyStore.CancelOpenDeletionAsync(tx, userId), ct);
        if (cancelled is null)
        {
            throw ProblemException.NotFound();   // sem pedido aberto (o trigger do banco responde NN011 -> 409 depois de scheduled_for)
        }
    }

    // ---------------------------------------------------------------- regras

    private static void Validate(AccountDeletionRequestDto? body)
    {
        if (body?.Confirm != true)
        {
            throw ProblemException.Validation(new FieldError("confirm", body?.Confirm is null ? "REQUIRED" : "MUST_BE_TRUE"));
        }

        if (body.BabyDecisions is { Count: > 50 })
        {
            throw ProblemException.Validation(new FieldError("baby_decisions", "TOO_MANY"));
        }

        var errors = new List<FieldError>();
        for (var i = 0; i < (body.BabyDecisions?.Count ?? 0); i++)
        {
            var d = body.BabyDecisions![i];
            if (d.BabyId is null)
            {
                errors.Add(new FieldError($"baby_decisions[{i}].baby_id", "REQUIRED"));
            }

            if (d.Action is not ("TRANSFER_OWNERSHIP" or "DELETE_BABY"))
            {
                errors.Add(new FieldError($"baby_decisions[{i}].action", d.Action is null ? "REQUIRED" : "UNSUPPORTED_VALUE"));
            }
        }

        if (errors.Count > 0)
        {
            throw ProblemException.Validation(errors);
        }
    }

    /// <summary>
    /// Pré-condições checadas ANTES de consumir a reautenticação (um pedido que seria recusado não queima o token): ser Owner ativo (senão 403 com o
    /// caminho de requisição de privacidade), não haver pedido aberto e a decisão do Owner sobre bebês compartilhados conforme a política.
    /// </summary>
    private static async Task CheckPreconditionsAsync(DbTx tx, Guid userId, AccountDeletionRequestDto body)
    {
        if ((await PrivacyStore.OwnedBabiesAsync(tx, userId)).Count == 0)
        {
            throw PrivacyContract.NotOwner();
        }

        if (await PrivacyStore.HasOpenDeletionAsync(tx, userId))
        {
            throw ProblemException.Conflict("DELETION_REQUEST_OPEN", "An account deletion request is already open");
        }

        var policy = await PrivacyStore.DeletionPolicyAsync(tx);
        var shared = await PrivacyStore.SharedBabiesAsync(tx, userId);
        var needsDecision = policy switch
        {
            "BLOCK" => shared.Any(b => b.Others > 0),
            "CASCADE" => shared.Any(b => b.Others > 0) && body.AcknowledgeOtherCaregivers != true,
            _ => false,   // TRANSFER_OWNERSHIP: o banco promove o cuidador ativo mais antigo; nada é apagado de terceiros
        };
        if (needsDecision)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, "OWNER_DECISION_REQUIRED", "Decide the destination of shared babies")
            {
                Extensions = new Dictionary<string, object?>
                {
                    ["deletion_policy"] = policy,
                    ["babies_requiring_decision"] = shared.Where(b => b.Others > 0).Select(b => b.BabyId).ToList(),
                },
            };
        }
    }

    internal static async Task<AccountDeletionDto> ToDtoAsync(DbTx tx, Guid userId, DeletionRow row)
    {
        var policy = row.PolicyApplied ?? await PrivacyStore.DeletionPolicyAsync(tx);
        var recipients = row.Status is "SCHEDULED" or "BLOCKED" ? (await PrivacyStore.SharedBabiesAsync(tx, userId)).Sum(b => b.Others) : 0;
        return Map(row, policy, recipients);
    }

    internal static AccountDeletionDto Map(DeletionRow row, string policy, int recipients)
    {
        var status = row.Status == "BLOCKED" ? "REQUESTED" : row.Status;   // BLOCKED (legado) = aguardando decisão do Owner
        var open = row.Status is "SCHEDULED" or "BLOCKED";
        // "Notificado" = enfileirado no outbox na mesma transação do pedido (o envio e-mail/push é do consumidor do outbox, módulo Notifications).
        var notification = recipients > 0 || row.Status == "COMPLETED"
            ? new CaregiversNotificationDto(
                row.RequestedAt, row.Status == "COMPLETED" ? row.CompletedAt : null, recipients,
                row.Status == "COMPLETED" ? [.. ScheduledEvents, .. CompletedEvents] : ScheduledEvents)
            : null;
        return new AccountDeletionDto(
            row.Id, status, policy, row.RequestedAt, row.GraceDays, open ? row.ScheduledFor : null, row.CompletedAt, notification);
    }
}
