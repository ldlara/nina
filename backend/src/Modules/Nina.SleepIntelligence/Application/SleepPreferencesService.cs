using System.Globalization;
using Nina.SharedKernel.Data;
using Nina.SharedKernel.Http;
using Nina.SleepIntelligence.Contracts;
using Nina.SleepIntelligence.Persistence;

namespace Nina.SleepIntelligence;

/// <summary>
/// Preferências de sono do bebê (RF-014): 1 linha por bebê em <c>sleep_schedule_preference</c> (entidade sincronizável: cada mudança gera versão e
/// change log). "Remover" zera os campos em vez de gerar tombstone: a linha de um bebê é única e um tombstone não pode ser ressuscitado (INV-20),
/// então zerar mantém <c>PUT</c> depois de <c>DELETE</c> possível e converge nos aparelhos como um upsert com campos nulos.
/// A previsão é calculada sob demanda a partir das preferências vigentes, portanto o "recálculo" (RF-012-A3) é automático.
/// </summary>
internal sealed class SleepPreferencesService(NinaDb db, ReferenceTable table, ISleepFeatureGate gate)
{
    public async Task<SleepPreferencesDto> GetAsync(Guid userId, Guid babyId, CancellationToken ct)
    {
        var dto = await db.InTransactionAsync(
            userId,
            async tx =>
            {
                (await BabyAccess.ResolveAsync(tx, babyId)).RequireRead();
                var baby = await SleepStore.GetBabyAsync(tx, babyId) ?? throw ProblemException.NotFound();
                var row = await SleepStore.GetPreferencesAsync(tx, babyId, forUpdate: false);
                return row is null ? Default(babyId, baby.CreatedAt) : ToDto(babyId, row);
            },
            ct);
        await gate.RequireAsync(userId, SleepFeatures.Preferences, ct);
        return dto;
    }

    /// <summary>Substitui o conjunto (<c>PUT</c>). Ordem das recusas: vínculo (404/403) -> flag (403) -> validação (400) -> <c>If-Match</c> (412).</summary>
    public async Task<SleepPreferencesDto> PutAsync(Guid userId, Guid babyId, SleepPreferences desired, long? ifMatchVersion, CancellationToken ct)
    {
        await RequireWriterAsync(userId, babyId, ct);
        var errors = SleepPreferencesValidator.Validate(desired, table);
        if (errors.Count > 0)
        {
            throw ProblemException.Validation(errors.Select(e => new FieldError(e.Field, e.Code)));
        }

        return await db.InTransactionAsync(userId, tx => ReplaceAsync(tx, babyId, desired, ifMatchVersion), ct);
    }

    /// <summary>Volta ao padrão por idade (<c>DELETE</c>), idempotente: sem linha, ou com campos já nulos, não gera nova versão.</summary>
    public async Task ResetAsync(Guid userId, Guid babyId, CancellationToken ct)
    {
        await RequireWriterAsync(userId, babyId, ct);
        await db.InTransactionAsync(
            userId,
            async tx =>
            {
                var row = await SleepStore.GetPreferencesAsync(tx, babyId, forUpdate: true);
                if (row is not null && row.ToPreferences() != SleepPreferences.None)
                {
                    await SleepStore.UpdatePreferencesAsync(tx, babyId, row.Id, SleepPreferences.None);
                }
            },
            ct);
    }

    private async Task RequireWriterAsync(Guid userId, Guid babyId, CancellationToken ct)
    {
        await db.InTransactionAsync(userId, async tx => (await BabyAccess.ResolveAsync(tx, babyId)).RequireWrite(), ct);
        await gate.RequireAsync(userId, SleepFeatures.Preferences, ct);
    }

    private static async Task<SleepPreferencesDto> ReplaceAsync(DbTx tx, Guid babyId, SleepPreferences desired, long? ifMatchVersion)
    {
        var baby = await SleepStore.GetBabyAsync(tx, babyId) ?? throw ProblemException.NotFound();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var current = await SleepStore.GetPreferencesAsync(tx, babyId, forUpdate: true);
            if (ifMatchVersion is { } expected && expected != (current?.Version ?? 0))
            {
                throw new ProblemException(StatusCodes.Status412PreconditionFailed, "VERSION_CONFLICT", "Version conflict");
            }

            if (current is not null)
            {
                // Substituição idêntica não cria versão nem change log (o PUT é idempotente).
                var saved = current.ToPreferences() == desired ? current : await SleepStore.UpdatePreferencesAsync(tx, babyId, current.Id, desired);
                return ToDto(babyId, saved);
            }

            if (desired == SleepPreferences.None)
            {
                return Default(babyId, baby.CreatedAt);
            }

            // Primeira gravação. Um PUT concorrente que ganhou a corrida faz o INSERT não devolver linha: relê e atualiza (ou falha o If-Match).
            if (await SleepStore.TryInsertPreferencesAsync(tx, babyId, desired) is { } inserted)
            {
                return ToDto(babyId, inserted);
            }
        }

        throw ProblemException.Conflict("CONFLICT", "Conflict");
    }

    private static SleepPreferencesDto Default(Guid babyId, DateTimeOffset createdAt) => new(babyId, null, null, null, 0, createdAt);

    private static SleepPreferencesDto ToDto(Guid babyId, PreferenceRow row) => new(
        babyId, row.TargetNapCount, FormatTime(row.BedtimeFrom), FormatTime(row.BedtimeTo), row.Version, row.UpdatedAt);

    private static string? FormatTime(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);
}
