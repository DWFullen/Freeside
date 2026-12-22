using Freeside.Core.Artifacts;
using Freeside.Core.Catalog;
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
/// Promotes verified uploads to delivery storage (#108; project.md §8, ADR 0004): the bytes are
/// copied once from quarantine to <c>sha256/{hex}</c>, hashed again on the way and published only
/// if they still match, never over an existing object. Then the quarantine copy goes, and the
/// build is created with its signed manifest. Builds come only from here, so only promoted,
/// verified bytes can be attached to a title version. Every step is safe to repeat.
/// </summary>
public sealed partial class UploadPromotion(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    BuildUploads uploads,
    IServiceProvider services,
    TimeProvider time,
    ILogger<UploadPromotion> logger)
{
    /// <summary>Promotes up to <paramref name="limit"/> verified uploads, oldest first. Returns how many were promoted.</summary>
    public async Task<int> RunOnceAsync(int limit = 5, CancellationToken cancellationToken = default)
    {
        if (services.GetService<IArtifactPublisher>() is null || services.GetService<IQuarantineStore>() is null)
        {
            return 0;
        }

        var ids = await db.BuildUploads.AsNoTracking()
            .Where(u => u.State == UploadState.Verified)
            .OrderBy(u => u.UpdatedAt).Select(u => u.Id).Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var promoted = 0;
        foreach (var id in ids)
        {
            if (await PromoteAsync(id, cancellationToken).ConfigureAwait(false))
            {
                promoted++;
            }
        }

        return promoted;
    }

    public async Task<bool> PromoteAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        var publisher = services.GetRequiredService<IArtifactPublisher>();
        var quarantine = services.GetRequiredService<IQuarantineStore>();
        var upload = await db.BuildUploads.SingleAsync(u => u.Id == uploadId, cancellationToken).ConfigureAwait(false);
        if (upload.State != UploadState.Verified)
        {
            return false;
        }

        var sha = upload.Sha256!;
        if ((await Operations.Takedowns.BlockedAsync(db, [sha], cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            // Bytes an operator blocked as malware never publish again (#249, ADR 0016).
            LogBlocked(logger, upload.Id, sha);
            await uploads.RejectAsync(upload, "This file was blocked as malware, so it can't be published.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
            await quarantine.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
            return false;
        }

        PublishResult result;
        try
        {
            var content = await quarantine.OpenReadAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
            await using (content.ConfigureAwait(false))
            {
                result = await publisher.PublishAsync(sha, upload.DeclaredSize, content, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FileNotFoundException)
        {
            // An earlier pass published and deleted the quarantine copy, then stopped before the
            // build was recorded. Only an object already at the address lets it finish.
            if (!await publisher.ExistsAsync(sha, upload.DeclaredSize, cancellationToken).ConfigureAwait(false))
            {
                await uploads.RejectAsync(upload, "The verified file went missing before it was published. Upload it again.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
                LogMissing(logger, upload.Id);
                return false;
            }

            result = new PublishResult(PublishOutcome.AlreadyPresent, "quarantine copy already gone");
        }

        if (result.Outcome == PublishOutcome.HashMismatch)
        {
            // The bytes changed after they were checked. Nothing was published; fail closed.
            LogMismatch(logger, upload.Id, result.Detail ?? "");
            await uploads.RejectAsync(upload, "The file changed after it was checked, so it wasn't published. Upload it again.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
            await quarantine.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
            return false;
        }

        await quarantine.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
        var build = new Build(Guid.NewGuid(), upload.TitleId, upload.Os, upload.Version, sha, upload.DeclaredSize, upload.FileName, time.GetUtcNow(), upload.ManifestJson);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                db.Builds.Add(build);
                var title = await db.Titles.SingleAsync(t => t.Id == upload.TitleId, ct).ConfigureAwait(false);
                title.RecordBuild(build.CreatedAt);
                upload.MarkPromoted(build.Id, time.GetUtcNow());
                var how = result.Outcome == PublishOutcome.Published ? "published" : "reused the existing object";
                await ledger.AppendAsync(uploads.Entry(upload, "build-upload.promoted", UploadState.Verified, $"{how} at {ArtifactRef.KeyFor(sha)} as build {build.Id:D}", "system"), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        LogPromoted(logger, upload.Id, build.Id, sha);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Upload {UploadId} promoted as build {BuildId} at sha256/{Sha256}.")]
    private static partial void LogPromoted(ILogger logger, Guid uploadId, Guid buildId, string sha256);

    [LoggerMessage(Level = LogLevel.Error, Message = "Upload {UploadId} has bytes blocked as malware (sha256/{Sha256}); rejected, nothing published.")]
    private static partial void LogBlocked(ILogger logger, Guid uploadId, string sha256);

    [LoggerMessage(Level = LogLevel.Error, Message = "Upload {UploadId} no longer matches its checked hash ({Detail}); rejected, nothing published.")]
    private static partial void LogMismatch(ILogger logger, Guid uploadId, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Verified upload {UploadId} is missing from quarantine and wasn't published; rejected.")]
    private static partial void LogMissing(ILogger logger, Guid uploadId);
}

/// <summary>Runs <see cref="UploadPromotion"/> in the worker every <see cref="UploadOptions.PipelineEvery"/>.</summary>
internal sealed partial class UploadPromotionService(IServiceScopeFactory scopes, IOptionsMonitor<UploadOptions> options, TimeProvider time, ILogger<UploadPromotionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<UploadPromotion>().RunOnceAsync(cancellationToken: stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.PipelineEvery, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The build promotion pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
