using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nina.Privacy.Export;
using Npgsql;

namespace Nina.Privacy.Worker;

/// <summary>
/// Trabalho assíncrono de privacidade (BE-008), executado no papel <c>nina_worker</c>: gera o arquivo de exportação, expira e apaga arquivos,
/// executa a exclusão de conta depois da janela de arrependimento (<c>nina.erase_user</c>: cascata/anonimização, ledger, revogação de sessões),
/// cumpre anonimizações e encerra pedidos de acesso/exportação. Toda decisão de tempo é do BANCO (<c>now()</c>): <c>erase_user</c> e
/// <c>fulfill_privacy_erasure</c> recusam antes de <c>scheduled_for</c> (NN008), então um relógio errado aqui não adianta a exclusão.
/// Jobs são idempotentes e por item (uma falha não derruba o lote); logs sem PII (só tipo de erro/SQLSTATE).
/// </summary>
public sealed partial class PrivacyJobs(
    WorkerDb worker, IExportStore store, ExportDocumentBuilder builder, IOptions<PrivacyOptions> options, ILogger<PrivacyJobs> logger)
{
    public bool Enabled => worker.Configured && options.Value.Worker.Enabled;

    /// <summary>Um ciclo completo (chamado pelo agendador e pelos testes). Cada etapa é independente.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!worker.Configured)
        {
            return;
        }

        var batch = Math.Max(1, options.Value.Worker.BatchSize);
        await StepAsync(() => ProcessExportsAsync(batch, cancellationToken), "exports");
        await StepAsync(() => ExpireExportsAsync(batch, cancellationToken), "expire");
        await StepAsync(() => DeleteInvalidatedFilesAsync(batch, cancellationToken), "invalidated");
        await StepAsync(() => ProcessDeletionsAsync(batch, cancellationToken), "deletions");
        await StepAsync(() => ProcessAnonymizationsAsync(batch, cancellationToken), "anonymizations");
        await StepAsync(() => CloseExportRequestsAsync(batch, cancellationToken), "close");
    }

    /// <summary>Atende um pedido de exportação específico (disparado logo após o pedido pelo <c>IBackgroundWork</c>; o ciclo periódico cobre o resto).</summary>
    public async Task ProcessExportAsync(Guid exportId, CancellationToken cancellationToken)
    {
        if (!worker.Configured)
        {
            return;
        }

        await StepAsync(() => GenerateAsync(exportId, cancellationToken), "export");
        await StepAsync(() => CloseExportRequestsAsync(1, cancellationToken), "close");
    }

    // ---------------------------------------------------------------- exportação

    private async Task ProcessExportsAsync(int batch, CancellationToken ct)
    {
        await worker.RunAsync(WorkerStore.ReopenStuckExportsAsync, ct);
        foreach (var id in await worker.RunAsync(tx => WorkerStore.PendingExportIdsAsync(tx, batch), ct))
        {
            await StepAsync(() => GenerateAsync(id, ct), "export");
        }
    }

    private async Task GenerateAsync(Guid exportId, CancellationToken ct)
    {
        var claimed = await worker.RunAsync(tx => WorkerStore.ClaimExportAsync(tx, exportId), ct);
        if (claimed is null)
        {
            return;   // outra instância (ou outro disparo) já o atendeu
        }

        var key = ExportKeys.For(claimed.Id);
        try
        {
            var content = await worker.RunAsync(tx => builder.BuildAsync(tx, claimed.UserId, claimed.BabyIds), ct);
            await store.SaveAsync(key, content, ct);
            var done = await worker.RunAsync(tx => WorkerStore.CompleteExportAsync(tx, claimed.Id, key, options.Value.ExportRetentionDays), ct);
            if (!done)
            {
                await store.DeleteAsync(key, ct);   // invalidado durante a geração (ex.: bebê excluído): não deixa arquivo órfão
            }
        }
#pragma warning disable CA1031 // qualquer falha de geração/armazenamento marca o pedido como FAILED; o ciclo segue
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogExportFailed(logger, ex.GetType().Name);
            await store.DeleteAsync(key, CancellationToken.None);
            await worker.RunAsync(tx => WorkerStore.FailExportAsync(tx, claimed.Id), CancellationToken.None);
        }
#pragma warning restore CA1031
    }

    private async Task ExpireExportsAsync(int batch, CancellationToken ct)
    {
        foreach (var id in await worker.RunAsync(tx => WorkerStore.ExpireReadyExportsAsync(tx, batch), ct))
        {
            await store.DeleteAsync(ExportKeys.For(id), ct);
        }
    }

    /// <summary>Consumidor do outbox <c>ExportFileInvalidated</c> (bebê excluído que estava numa exportação): apaga o arquivo no armazenamento.</summary>
    private async Task DeleteInvalidatedFilesAsync(int batch, CancellationToken ct)
    {
        foreach (var (id, exportId) in await worker.RunAsync(tx => WorkerStore.PendingInvalidationsAsync(tx, batch), ct))
        {
            await store.DeleteAsync(ExportKeys.For(exportId), ct);
            await worker.RunAsync(tx => WorkerStore.MarkOutboxProcessedAsync(tx, id), ct);
        }
    }

    private async Task CloseExportRequestsAsync(int batch, CancellationToken ct)
    {
        foreach (var closing in await worker.RunAsync(tx => WorkerStore.ExportRequestsToCloseAsync(tx, batch), ct))
        {
            await StepAsync(() => worker.RunAsync(tx => WorkerStore.ClosePrivacyRequestAsync(tx, closing), ct), "close-request");
        }
    }

    // ---------------------------------------------------------------- exclusão e anonimização

    private async Task ProcessDeletionsAsync(int batch, CancellationToken ct)
    {
        foreach (var due in await worker.RunAsync(tx => WorkerStore.DueDeletionsAsync(tx, batch), ct))
        {
            await EraseAsync(due.UserId, tx => WorkerStore.EraseUserAsync(tx, due.UserId), "erase-user", ct);
        }
    }

    private async Task ProcessAnonymizationsAsync(int batch, CancellationToken ct)
    {
        foreach (var due in await worker.RunAsync(tx => WorkerStore.DueAnonymizationsAsync(tx, batch), ct))
        {
            await EraseAsync(due.UserId, tx => WorkerStore.FulfillAnonymizationAsync(tx, due.Id), "anonymize", ct);
        }
    }

    /// <summary>
    /// Executa a função de exclusão/anonimização e, só se ela tiver passado, apaga os arquivos de exportação da pessoa (o banco zera os
    /// <c>file_ref</c>; o worker lê os ids antes). Erro de regra do banco (NN*) não derruba o ciclo: o pedido segue no estado atual e é
    /// reavaliado no próximo ciclo (ex.: política BLOCK, confirmação ausente, deixou de ser Owner).
    /// </summary>
    private async Task EraseAsync(Guid userId, Func<Nina.SharedKernel.Data.DbTx, Task> erase, string step, CancellationToken ct)
    {
        var files = await worker.RunAsync(tx => WorkerStore.ExportsWithFileAsync(tx, userId), ct);
        try
        {
            await worker.RunAsync(erase, ct);
        }
        catch (PostgresException ex) when (ex.SqlState?.StartsWith("NN", StringComparison.Ordinal) == true)
        {
            LogRuleRefused(logger, step, ex.SqlState!);
            return;
        }

        foreach (var id in files)
        {
            await store.DeleteAsync(ExportKeys.For(id), ct);
        }
    }

    private async Task StepAsync(Func<Task> step, string name)
    {
#pragma warning disable CA1031 // uma etapa com falha não impede as demais; o próximo ciclo tenta de novo
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogStepFailed(logger, name, ex is PostgresException pg ? pg.SqlState ?? "pg" : ex.GetType().Name);
        }
#pragma warning restore CA1031
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Privacy: geração de exportação falhou ({ExceptionType})")]
    private static partial void LogExportFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Privacy: {Step} recusado pelo banco ({SqlState}); será reavaliado no próximo ciclo")]
    private static partial void LogRuleRefused(ILogger logger, string step, string sqlState);

    [LoggerMessage(Level = LogLevel.Error, Message = "Privacy: etapa {Step} falhou ({Reason})")]
    private static partial void LogStepFailed(ILogger logger, string step, string reason);
}

/// <summary>Agendador do worker: executa <see cref="PrivacyJobs.RunOnceAsync"/> a cada <c>Privacy:Worker:PollSeconds</c> enquanto houver <c>ConnectionStrings:Worker</c>.</summary>
public sealed class PrivacyWorker(PrivacyJobs jobs, IOptions<PrivacyOptions> options) : Microsoft.Extensions.Hosting.BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!jobs.Enabled)
        {
            return;
        }

        var period = TimeSpan.FromSeconds(Math.Max(1, options.Value.Worker.PollSeconds));
        using var timer = new PeriodicTimer(period);
        do
        {
            await jobs.RunOnceAsync(stoppingToken);
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
