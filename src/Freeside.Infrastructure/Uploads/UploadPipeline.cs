using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>
/// Moves uploads through quarantine (#105, #106): once an upload's last write grant has expired,
/// its type and size are checked, then the malware scan decides. A clean scan plus the
/// developer's signed manifest (#107) verifies it;
/// any hit rejects it, deletes the blob and opens a review of the developer's uploads; a failed,
/// unknown or overdue scan rejects it too (fail closed, AGENTS.md invariant 15).
/// </summary>
public sealed partial class UploadPipeline(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    BuildUploads uploads,
    UploadChecks checks,
    UploadReviews reviews,
    IServiceProvider services,
    IOptionsMonitor<UploadOptions> options,
    TimeProvider time,
    ILogger<UploadPipeline> logger)
{
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (services.GetService<IQuarantineStore>() is null)
        {
            return;
        }

        var now = time.GetUtcNow();
        var toCheck = await db.BuildUploads.AsNoTracking()
            .Where(u => u.State == UploadState.Uploaded && u.WritableUntil <= now)
            .OrderBy(u => u.UpdatedAt).Select(u => u.Id).Take(20)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in toCheck)
        {
            await checks.CheckAsync(id, cancellationToken).ConfigureAwait(false);
        }

        var scanning = await db.BuildUploads
            .Where(u => u.State == UploadState.Scanning)
            .OrderBy(u => u.UpdatedAt).Take(50)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var upload in scanning)
        {
            await ScanAsync(upload, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ScanAsync(BuildUpload upload, CancellationToken cancellationToken)
    {
        if (upload.ScanCleanAt is { } cleanAt)
        {
            await AwaitManifestAsync(upload, cleanAt, cancellationToken).ConfigureAwait(false);
            return;
        }

        var store = services.GetRequiredService<IQuarantineStore>();
        var scanner = services.GetService<IMalwareScanResults>();
        var verdict = scanner is null
            ? new ScanVerdict(ScanOutcome.Pending, "no scanner configured")
            : await scanner.GetAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
        switch (verdict.Outcome)
        {
            case ScanOutcome.Clean:
                await unitOfWork.ExecuteAsync(
                    async ct =>
                    {
                        upload.MarkScanClean(time.GetUtcNow());
                        await ledger.AppendAsync(uploads.Entry(upload, "build-upload.scan-clean", UploadState.Scanning, $"malware scan: {verdict.Detail}", "scanner"), ct).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
                await AwaitManifestAsync(upload, upload.ScanCleanAt!.Value, cancellationToken).ConfigureAwait(false);
                return;

            case ScanOutcome.Malicious:
                LogMalware(logger, upload.Id, upload.DeveloperId, verdict.Detail);
                await uploads.RejectAsync(upload, "The malware scan flagged this file. It has been removed, and your uploads are paused while we review it.", "scanner", violation: true, cancellationToken).ConfigureAwait(false);
                await store.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
                await reviews.OpenAsync(upload.DeveloperId, $"malware scan hit on upload {upload.Id}: {verdict.Detail}", cancellationToken).ConfigureAwait(false);
                return;

            case ScanOutcome.Failed:
                await uploads.RejectAsync(upload, $"The malware scan couldn't check this file ({verdict.Detail}). Please upload it again.", "scanner", cancellationToken: cancellationToken).ConfigureAwait(false);
                await store.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
                return;

            case ScanOutcome.Pending:
            default:
                if (time.GetUtcNow() - upload.UpdatedAt > options.CurrentValue.ScanTimeout)
                {
                    LogScanTimeout(logger, upload.Id, verdict.Detail);
                    await uploads.RejectAsync(upload, "The malware scan didn't finish in time. Please upload the file again.", "scanner", cancellationToken: cancellationToken).ConfigureAwait(false);
                    await store.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
                }

                return;
        }
    }

    // #107: verified once the developer's signed manifest is in; rejected if it never comes.
    private async Task AwaitManifestAsync(BuildUpload upload, DateTimeOffset cleanAt, CancellationToken cancellationToken)
    {
        if (upload.ManifestJson is not null)
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    upload.MarkVerified(time.GetUtcNow());
                    await ledger.AppendAsync(uploads.Entry(upload, "build-upload.state", UploadState.Scanning, "scan clean and signed manifest matches", "system"), ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (time.GetUtcNow() - cleanAt > options.CurrentValue.ManifestTimeout)
        {
            await uploads.RejectAsync(upload, "No signed manifest arrived in time. Upload the build again and sign its manifest.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
            await services.GetRequiredService<IQuarantineStore>().DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malware scan hit on upload {UploadId} from developer {DeveloperId}: {Detail}.")]
    private static partial void LogMalware(ILogger logger, Guid uploadId, Guid developerId, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "No malware scan result for upload {UploadId} in time ({Detail}); rejected.")]
    private static partial void LogScanTimeout(ILogger logger, Guid uploadId, string detail);
}

/// <summary>Runs <see cref="UploadPipeline"/> in the worker every <see cref="UploadOptions.PipelineEvery"/>.</summary>
internal sealed partial class UploadPipelineService(IServiceScopeFactory scopes, IOptionsMonitor<UploadOptions> options, TimeProvider time, ILogger<UploadPipelineService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<UploadPipeline>().RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.PipelineEvery, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The upload pipeline pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
