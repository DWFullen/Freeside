using Freeside.Core.Artifacts;
using Freeside.Core.Media;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Media;

/// <summary>
/// Takes title media from quarantine to the artifact store (#205, ADR 0017), in the worker. The
/// malware scan decides first: a hit rejects it, deletes the original and opens a review of the
/// developer's uploads; a failed, unknown or overdue scan rejects it too (fail closed, AGENTS.md
/// invariant 15). A clean original is decoded and re-encoded (<see cref="ImageReencoder"/>); one
/// that won't decode as the image its header claims is a violation. Both renditions are published
/// at <c>sha256/{hex}</c>, never over an existing object, before the row says so, and only then is
/// the original deleted, so every step is safe to repeat. A new cover replaces the old one in the
/// same transaction.
/// </summary>
public sealed partial class TitleMediaPipeline(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    Core.Ledger.ILedgerWriter ledger,
    TitleMediaUploads uploads,
    UploadReviews reviews,
    IServiceProvider services,
    IOptionsMonitor<UploadOptions> options,
    TimeProvider time,
    ILogger<TitleMediaPipeline> logger)
{
    public async Task<int> RunOnceAsync(int limit = 20, CancellationToken cancellationToken = default)
    {
        if (services.GetService<IQuarantineStore>() is null || services.GetService<IArtifactPublisher>() is null)
        {
            return 0;
        }

        var ids = await db.TitleMedia.AsNoTracking()
            .Where(m => m.State == MediaState.Scanning)
            .OrderBy(m => m.UpdatedAt).Select(m => m.Id).Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var published = 0;
        foreach (var id in ids)
        {
            if (await ProcessAsync(id, cancellationToken).ConfigureAwait(false))
            {
                published++;
            }
        }

        return published;
    }

    /// <summary>Moves one item along. Returns true if it was published.</summary>
    public async Task<bool> ProcessAsync(Guid mediaId, CancellationToken cancellationToken = default)
    {
        var store = services.GetRequiredService<IQuarantineStore>();
        var media = await db.TitleMedia.SingleAsync(m => m.Id == mediaId, cancellationToken).ConfigureAwait(false);
        if (media.State != MediaState.Scanning)
        {
            return false;
        }

        var scanner = services.GetService<IMalwareScanResults>();
        var verdict = scanner is null
            ? new ScanVerdict(ScanOutcome.Pending, "no scanner configured")
            : await scanner.GetAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
        switch (verdict.Outcome)
        {
            case ScanOutcome.Clean:
                return await PublishAsync(media, store, verdict, cancellationToken).ConfigureAwait(false);

            case ScanOutcome.Malicious:
                LogMalware(logger, media.Id, media.DeveloperId, verdict.Detail);
                await uploads.RejectAsync(media, "The malware scan flagged this image. It has been removed, and your uploads are paused while we review it.", "scanner", violation: true, cancellationToken).ConfigureAwait(false);
                await store.DeleteAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
                await reviews.OpenAsync(media.DeveloperId, $"malware scan hit on title media {media.Id}: {verdict.Detail}", cancellationToken).ConfigureAwait(false);
                return false;

            case ScanOutcome.Failed:
                await uploads.RejectAsync(media, $"The malware scan couldn't check this image ({verdict.Detail}). Please upload it again.", "scanner", cancellationToken: cancellationToken).ConfigureAwait(false);
                await store.DeleteAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
                return false;

            case ScanOutcome.Pending:
            default:
                if (time.GetUtcNow() - media.UpdatedAt > options.CurrentValue.ScanTimeout)
                {
                    LogScanTimeout(logger, media.Id, verdict.Detail);
                    await uploads.RejectAsync(media, "The malware scan didn't finish in time. Please upload the image again.", "scanner", cancellationToken: cancellationToken).ConfigureAwait(false);
                    await store.DeleteAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
                }

                return false;
        }
    }

    private async Task<bool> PublishAsync(TitleMedia media, IQuarantineStore store, ScanVerdict verdict, CancellationToken cancellationToken)
    {
        if ((await Operations.Takedowns.BlockedAsync(db, [media.SourceSha256], cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            await uploads.RejectAsync(media, "This file was blocked as malware, so it can't be published.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
            await store.DeleteAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
            return false;
        }

        byte[] original;
        try
        {
            original = await ReadAsync(store, media.BlobName, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            await uploads.RejectAsync(media, "The image went missing before it was published. Please upload it again.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (original.LongLength != media.SourceBytes
            || !string.Equals(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original)), media.SourceSha256, StringComparison.Ordinal))
        {
            // The quarantine copy isn't what was checked. Nothing is published; fail closed.
            LogMismatch(logger, media.Id);
            await uploads.RejectAsync(media, "The image changed after it was checked, so it wasn't published. Please upload it again.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
            await store.DeleteAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
            return false;
        }

        EncodedImage full, thumb;
        try
        {
            (full, thumb) = ImageReencoder.Reencode(original, media.SourceKind);
        }
        catch (ImageRejectedException ex)
        {
            await uploads.RejectAsync(media, ex.Message, "system", violation: true, cancellationToken).ConfigureAwait(false);
            await store.DeleteAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
            await reviews.ConsiderAsync(media.DeveloperId, cancellationToken).ConfigureAwait(false);
            return false;
        }

        var publisher = services.GetRequiredService<IArtifactPublisher>();
        foreach (var image in new[] { full, thumb })
        {
            using var stream = new MemoryStream(image.Bytes, writable: false);
            var result = await publisher.PublishAsync(image.Sha256, image.Bytes.LongLength, stream, cancellationToken).ConfigureAwait(false);
            if (result.Outcome == PublishOutcome.HashMismatch)
            {
                throw new InvalidOperationException($"Publishing media {media.Id} failed: {result.Detail}");
            }
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                if (media.Kind == MediaKind.Cover)
                {
                    var old = await db.TitleMedia
                        .Where(m => m.TitleId == media.TitleId && m.Kind == MediaKind.Cover && m.State == MediaState.Published)
                        .ToListAsync(ct).ConfigureAwait(false);
                    foreach (var previous in old)
                    {
                        previous.Remove(time.GetUtcNow());
                        await ledger.AppendAsync(uploads.Entry(previous, "title-media.removed", MediaState.Published, $"replaced by cover {media.Id:D}", "system"), ct).ConfigureAwait(false);
                    }

                    // The unique index allows one published cover: the old one goes first.
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }

                media.MarkPublished(full.Sha256, full.Width, full.Height, thumb.Sha256, thumb.Width, thumb.Height, time.GetUtcNow());
                await ledger.AppendAsync(
                    uploads.Entry(media, "title-media.published", MediaState.Scanning, $"malware scan: {verdict.Detail}; re-encoded as {ArtifactRef.KeyFor(full.Sha256)} ({full.Width}x{full.Height}) and {ArtifactRef.KeyFor(thumb.Sha256)} ({thumb.Width}x{thumb.Height})", "system"),
                    ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        await store.DeleteAsync(media.BlobName, cancellationToken).ConfigureAwait(false);
        LogPublished(logger, media.Id, full.Sha256);
        return true;
    }

    private static async Task<byte[]> ReadAsync(IQuarantineStore store, string blobName, CancellationToken cancellationToken)
    {
        var stream = await store.OpenReadAsync(blobName, cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > TitleMedia.MaxSourceBytes)
                {
                    // Bigger than anything accepted: it can't be the checked original.
                    return [];
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Title media {MediaId} published at sha256/{Sha256}.")]
    private static partial void LogPublished(ILogger logger, Guid mediaId, string sha256);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Malware scan hit on title media {MediaId} from developer {DeveloperId}: {Detail}.")]
    private static partial void LogMalware(ILogger logger, Guid mediaId, Guid developerId, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "No malware scan result for title media {MediaId} in time ({Detail}); rejected.")]
    private static partial void LogScanTimeout(ILogger logger, Guid mediaId, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Title media {MediaId} in quarantine no longer matches its checked hash; rejected, nothing published.")]
    private static partial void LogMismatch(ILogger logger, Guid mediaId);
}

/// <summary>Runs <see cref="TitleMediaPipeline"/> in the worker every <see cref="UploadOptions.PipelineEvery"/>.</summary>
internal sealed partial class TitleMediaPipelineService(IServiceScopeFactory scopes, IOptionsMonitor<UploadOptions> options, TimeProvider time, ILogger<TitleMediaPipelineService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<TitleMediaPipeline>().RunOnceAsync(cancellationToken: stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.PipelineEvery, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The title media pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
