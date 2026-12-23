using Microsoft.Extensions.Options;
using Xyz.PredictiveAnalytics.Api.Auth;
using Xyz.PredictiveAnalytics.Api.Messaging;

namespace Xyz.PredictiveAnalytics.Api.DataImport;

/// <summary>Parses queued uploads, seeds them into PostgreSQL, evaluates alarms, and messages the uploading admin.</summary>
public sealed class ImportWorker(
    ImportQueue queue,
    ImportFileStore files,
    IImportRepository imports,
    IBlueprintImportService blueprint,
    IMessageRepository messages,
    IAlarmNotifier notifier,
    AlarmEvaluator alarms,
    IOptions<ImportOptions> options,
    ILogger<ImportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var jobId in await imports.GetPendingJobIdsAsync(stoppingToken))
            {
                await queue.EnqueueAsync(jobId, stoppingToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not reload pending import jobs; new uploads will still be processed");
        }

        await foreach (var jobId in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessAsync(jobId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Import job {JobId} could not be processed", jobId);
            }
        }
    }

    private async Task ProcessAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var job = await imports.StartJobAsync(jobId, cancellationToken);
        if (job is null)
        {
            return;
        }

        var settings = options.Value;
        ParseResult? parsed = null;
        try
        {
            if (ImportKinds.Blueprint.Contains(job.ImportType))
            {
                await ProcessBlueprintAsync(job, settings.MaxStoredErrors, cancellationToken);
                return;
            }

            using (var reader = files.OpenText(job.Id, job.FileType))
            {
                parsed = ImportFileParser.Parse(reader, job.FileType, settings.MaxStoredErrors);
            }

            if (parsed.FatalError is not null)
            {
                await FailAsync(job, parsed.FatalError, parsed, cancellationToken);
                return;
            }

            if (parsed.Rows.Count == 0)
            {
                await FailAsync(job, "The file has no valid rows.", parsed, cancellationToken);
                return;
            }

            var completed = await imports.CompleteJobAsync(job.Id, settings.OrganizationCode, parsed, cancellationToken);
            logger.LogInformation(
                "Import {JobId} ({FileName}) completed: {RowsRead} rows read, {RowsRejected} rejected",
                job.Id, job.FileName, completed.RowsRead, completed.RowsRejected);

            var inserted = completed.Summary?.TryGetProperty("readingsInserted", out var value) == true ? value.GetInt64() : 0;
            await NotifyUploaderAsync(
                job,
                completed.RowsRejected > 0 ? "warning" : "info",
                $"Import completed: {job.FileName}",
                $"{inserted:N0} readings seeded from {completed.RowsRead:N0} rows" +
                (completed.RowsRejected > 0 ? $"; {completed.RowsRejected:N0} rows were rejected." : "."),
                cancellationToken);

            await alarms.EvaluateAsync(null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Import {JobId} failed", job.Id);
            await FailAsync(job, "The file could not be imported. Check the API log for details.", parsed, cancellationToken);
        }
        finally
        {
            files.Delete(job.Id, job.FileType);
        }
    }

    private async Task ProcessBlueprintAsync(ImportJob job, int maxErrors, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = files.OpenText(job.Id, job.FileType);
            var role = await imports.GetUploaderRoleAsync(job.UserId, cancellationToken) ?? "user";
            var result = await blueprint.ImportAsync(job.UserId, role, job.ImportType, reader, maxErrors, cancellationToken);
            var parsed = new ParseResult([], result.RowsRead, result.RowsRejected, result.Errors, result.FatalError);
            if (result.FatalError is not null)
            {
                await FailAsync(job, result.FatalError, parsed, cancellationToken);
                return;
            }

            await imports.CompleteBlueprintJobAsync(job.Id, result, cancellationToken);
            await NotifyUploaderAsync(
                job,
                result.RowsRejected > 0 ? "warning" : "info",
                $"Import completed: {job.FileName}",
                $"{result.RowsRead - result.RowsRejected:N0} {job.ImportType} rows imported" +
                (result.RowsRejected > 0 ? $"; {result.RowsRejected:N0} rows were rejected." : "."),
                cancellationToken);
            if (job.ImportType == ImportKinds.Telemetry)
            {
                await alarms.EvaluateAsync(null, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Import {JobId} failed", job.Id);
            await FailAsync(job, "The file could not be imported. Check the API log for details.", null, cancellationToken);
        }
        finally
        {
            files.Delete(job.Id, job.FileType);
        }
    }

    private async Task FailAsync(ImportJob job, string reason, ParseResult? parsed, CancellationToken cancellationToken)
    {
        await imports.FailJobAsync(job.Id, reason, parsed, cancellationToken);
        await NotifyUploaderAsync(job, "critical", $"Import failed: {job.FileName}", reason, cancellationToken);
    }

    private async Task NotifyUploaderAsync(
        ImportJob job,
        string severity,
        string title,
        string body,
        CancellationToken cancellationToken)
    {
        var message = await messages.CreateAsync(job.UserId, "import", severity, title, body, cancellationToken);
        await notifier.SendToUserAsync(job.UserId, message, cancellationToken);
    }
}
