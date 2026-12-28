using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Media;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Infrastructure.Media;

/// <summary>A media change that can't be made. The message is safe to show the developer.</summary>
public sealed class MediaRefusedException : Exception
{
    public MediaRefusedException()
    {
    }

    public MediaRefusedException(string message)
        : base(message)
    {
    }

    public MediaRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A developer's covers and screenshots (#205; project.md §3.1). The web tier takes the original
/// in one request, checks its size, type and pixel size from the bytes (never the name), and
/// writes it to quarantine; it never decodes it. <see cref="TitleMediaPipeline"/> in the worker
/// takes it from there. Every state change is a ledger row.
/// </summary>
public sealed class TitleMediaUploads(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IServiceProvider services,
    TimeProvider time)
{
    public const string SubjectType = "title-media";

    /// <summary>How long a rejection stays on the developer's page.</summary>
    public static readonly TimeSpan ShowRejectedFor = TimeSpan.FromDays(7);

    public bool Enabled => services.GetService<IQuarantineStore>() is not null;

    public async Task<TitleMedia> UploadAsync(Guid accountId, Guid titleId, MediaKind kind, string? altText, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var store = services.GetService<IQuarantineStore>() ?? throw new MediaRefusedException("Image uploads aren't available right now.");
        var developer = await OwnTitleAsync(accountId, titleId, cancellationToken).ConfigureAwait(false);
        if (await services.GetRequiredService<UploadReviews>().IsOpenAsync(developer.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new MediaRefusedException("Your uploads are paused for review after repeated rejections. We'll be in touch; what's published is unaffected.");
        }

        var bytes = await ReadAsync(content, cancellationToken).ConfigureAwait(false);
        var header = ImageTypes.Read(bytes)
            ?? throw new MediaRefusedException("Covers and screenshots must be PNG, JPEG or WebP images. The type is checked from the file's content, not its name.");
        if (TitleMedia.CheckSize(header) is { } problem)
        {
            throw new MediaRefusedException(problem);
        }

        var live = await db.TitleMedia.AsNoTracking()
            .Where(m => m.TitleId == titleId && m.Kind == kind && (m.State == MediaState.Scanning || m.State == MediaState.Published))
            .Select(m => new { m.State, m.Position })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var position = 0;
        if (kind == MediaKind.Cover)
        {
            if (live.Any(m => m.State == MediaState.Scanning))
            {
                throw new MediaRefusedException("A new cover is already being checked. Wait for it to finish, then upload another if you need to.");
            }
        }
        else
        {
            if (live.Count >= TitleMedia.MaxScreenshots)
            {
                throw new MediaRefusedException($"A title can have at most {TitleMedia.MaxScreenshots} screenshots. Remove one first.");
            }

            position = live.Count == 0 ? 0 : live.Max(m => m.Position) + 1;
        }

        TitleMedia media;
        try
        {
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            media = new TitleMedia(Guid.NewGuid(), developer.Id, titleId, kind, altText ?? "", position, header, sha, bytes.Length, time.GetUtcNow());
        }
        catch (ArgumentException ex)
        {
            throw new MediaRefusedException(ex.Message, ex);
        }

        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    db.TitleMedia.Add(media);
                    await ledger.AppendAsync(Entry(media, "title-media.uploaded", null, $"{kind} {header.Kind} {header.Width}x{header.Height}, {bytes.Length} bytes, sha256 {media.SourceSha256}", $"account:{accountId:D}"), ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            throw new MediaRefusedException("A new cover is already being checked.", ex);
        }

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            await store.WriteAsync(media.BlobName, stream, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RejectAsync(media, "The image couldn't be stored for checking. Please upload it again.", "system", cancellationToken: CancellationToken.None).ConfigureAwait(false);
            throw new MediaRefusedException("The image couldn't be stored for checking. Please upload it again.", ex);
        }

        return media;
    }

    /// <summary>The title's media in progress and published, plus recent rejections, in display order.</summary>
    public async Task<IReadOnlyList<TitleMedia>> MineAsync(Guid accountId, Guid titleId, CancellationToken cancellationToken = default)
    {
        await OwnTitleAsync(accountId, titleId, cancellationToken).ConfigureAwait(false);
        var since = time.GetUtcNow() - ShowRejectedFor;
        return await db.TitleMedia.AsNoTracking()
            .Where(m => m.TitleId == titleId && (m.State == MediaState.Scanning || m.State == MediaState.Published || (m.State == MediaState.Rejected && m.UpdatedAt > since)))
            .OrderBy(m => m.Kind).ThenBy(m => m.Position).ThenBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops showing published media. Nothing is deleted: published bytes are immutable.</summary>
    public Task RemoveAsync(Guid accountId, Guid mediaId, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, mediaId, "title-media.removed", (media, _, now) =>
        {
            media.Remove(now);
            return Task.FromResult<string?>(null);
        }, cancellationToken);

    public Task SetAltTextAsync(Guid accountId, Guid mediaId, string? altText, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, mediaId, "title-media.alt-text", (media, _, now) =>
        {
            media.SetAltText(altText ?? "", now);
            return Task.FromResult<string?>(media.AltText);
        }, cancellationToken);

    /// <summary>Swaps a screenshot with its neighbour: earlier if <paramref name="earlier"/>, else later.</summary>
    public Task MoveAsync(Guid accountId, Guid mediaId, bool earlier, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, mediaId, "title-media.moved", async (media, ct, now) =>
        {
            if (media.Kind != MediaKind.Screenshot)
            {
                throw new InvalidOperationException("Only screenshots have an order.");
            }

            var neighbours = db.TitleMedia.Where(m => m.TitleId == media.TitleId && m.Kind == MediaKind.Screenshot && m.Id != media.Id
                && (m.State == MediaState.Scanning || m.State == MediaState.Published));
            var other = await (earlier
                    ? neighbours.Where(m => m.Position < media.Position).OrderByDescending(m => m.Position)
                    : neighbours.Where(m => m.Position > media.Position).OrderBy(m => m.Position))
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (other is null)
            {
                return null;
            }

            var mine = media.Position;
            media.MoveTo(other.Position, now);
            other.MoveTo(mine, now);
            return $"position {media.Position}";
        }, cancellationToken);

    /// <summary>Rejects media still being scanned, with a ledger row.</summary>
    internal Task RejectAsync(TitleMedia media, string reason, string actor, bool violation = false, CancellationToken cancellationToken = default) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var previous = media.State;
                media.Reject(reason, time.GetUtcNow(), violation);
                await ledger.AppendAsync(Entry(media, "title-media.rejected", previous, media.RejectReason, actor), ct).ConfigureAwait(false);
            },
            cancellationToken);

    internal LedgerEntry Entry(TitleMedia media, string type, MediaState? previous, string? reason, string actor) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = media.Id.ToString("D"),
        PreviousState = previous?.ToString(),
        NextState = media.State.ToString(),
        Source = "uploads",
        Actor = actor,
        Reason = reason is null || reason.Length <= LedgerEntry.MaxReasonLength ? reason : reason[..LedgerEntry.MaxReasonLength],
        CorrelationId = $"media-{media.Id:N}",
    };

    private async Task EditAsync(Guid accountId, Guid mediaId, string entryType, Func<TitleMedia, CancellationToken, DateTimeOffset, Task<string?>> change, CancellationToken cancellationToken)
    {
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var media = await (
                        from m in db.TitleMedia
                        join developer in db.Developers on m.DeveloperId equals developer.Id
                        where m.Id == mediaId && developer.AccountId == accountId && developer.Status != DeveloperStatus.Closed
                        select m)
                    .SingleOrDefaultAsync(ct).ConfigureAwait(false)
                    ?? throw new MediaRefusedException("No such image.");
                var previous = media.State;
                string? detail;
                try
                {
                    detail = await change(media, ct, time.GetUtcNow()).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    throw new MediaRefusedException(ex.Message, ex);
                }

                await ledger.AppendAsync(Entry(media, entryType, previous, detail, $"account:{accountId:D}"), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Developer> OwnTitleAsync(Guid accountId, Guid titleId, CancellationToken cancellationToken)
    {
        var developer = await db.Developers.AsNoTracking().SingleOrDefaultAsync(d => d.AccountId == accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new MediaRefusedException("Only a developer can upload images.");
        if (developer.Status == DeveloperStatus.Closed)
        {
            throw new MediaRefusedException("This developer account is closed.");
        }

        return await db.Titles.AsNoTracking().AnyAsync(t => t.Id == titleId && t.DeveloperId == developer.Id, cancellationToken).ConfigureAwait(false)
            ? developer
            : throw new MediaRefusedException("That title isn't yours.");
    }

    // Reads at most one byte past the limit, so an oversized upload is refused without reading it all.
    private static async Task<byte[]> ReadAsync(Stream content, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > TitleMedia.MaxSourceBytes)
            {
                throw new MediaRefusedException($"An image can be at most {TitleMedia.MaxSourceBytes / (1024 * 1024)} MB.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.Length > 0 ? buffer.ToArray() : throw new MediaRefusedException("Choose an image to upload.");
    }
}
