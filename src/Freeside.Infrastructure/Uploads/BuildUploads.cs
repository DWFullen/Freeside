using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>An upload that can't start or finish. The message is safe to show the developer.</summary>
public sealed class UploadRefusedException : Exception
{
    public UploadRefusedException()
    {
    }

    public UploadRefusedException(string message)
        : base(message)
    {
    }

    public UploadRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What the uploader needs to start or resume.</summary>
/// <param name="UploadedBlocks">Block IDs already in quarantine, so a resumed upload skips them.</param>
public sealed record UploadStatus(
    Guid Id,
    UploadState State,
    string? RejectReason,
    long Size,
    long BlockSize,
    int BlockCount,
    IReadOnlyCollection<string> UploadedBlocks,
    UploadTarget? Target);

/// <summary>An unsigned Nostr event for the developer's signer: <c>pubkey</c>, <c>id</c> and <c>sig</c> are theirs to add.</summary>
public sealed record ManifestTemplate(int Kind, long CreatedAt, IReadOnlyList<IReadOnlyList<string>> Tags, string Content);

/// <summary>
/// Resumable build uploads into quarantine (#104; project.md §3.1, §8). The developer's browser
/// writes fixed-size blocks straight to the quarantine store with a write-only grant; this service
/// only starts, re-grants, reports and commits. Commit checks every block is present at its
/// expected size and the whole matches the declared size. Every state change is a ledger row.
/// </summary>
public sealed partial class BuildUploads(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IServiceProvider services,
    IOptionsMonitor<UploadOptions> options,
    TimeProvider time,
    ILogger<BuildUploads> logger)
{
    public const string SubjectType = "build-upload";

    public bool Enabled => services.GetService<IQuarantineStore>() is not null;

    public async Task<UploadStatus> StartAsync(Guid accountId, Guid titleId, BuildOs os, string version, string fileName, long size, CancellationToken cancellationToken = default)
    {
        var store = Store();
        var settings = options.CurrentValue;
        var developer = await db.Developers.AsNoTracking().SingleOrDefaultAsync(d => d.AccountId == accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new UploadRefusedException("Only a developer can upload builds.");
        if (developer.Status == DeveloperStatus.Closed)
        {
            throw new UploadRefusedException("This developer account is closed.");
        }

        if (!await db.Titles.AsNoTracking().AnyAsync(t => t.Id == titleId && t.DeveloperId == developer.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new UploadRefusedException("That title isn't yours.");
        }

        if (size > settings.MaxFileBytes)
        {
            throw new UploadRefusedException($"A build file can be at most {Gib(settings.MaxFileBytes)}.");
        }

        if (await services.GetRequiredService<UploadReviews>().IsOpenAsync(developer.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new UploadRefusedException("Your uploads are paused for review after repeated rejections. We'll be in touch; existing builds are unaffected.");
        }

        var versionBytes = await db.Builds.AsNoTracking().Where(b => b.TitleId == titleId && b.Version == version).SumAsync(b => (long?)b.SizeBytes, cancellationToken).ConfigureAwait(false) ?? 0;
        versionBytes += await db.BuildUploads.AsNoTracking()
            .Where(u => u.TitleId == titleId && u.Version == version && u.State != UploadState.Rejected && u.State != UploadState.Promoted)
            .SumAsync(u => (long?)u.DeclaredSize, cancellationToken).ConfigureAwait(false) ?? 0;
        if (versionBytes + size > settings.MaxVersionBytes)
        {
            throw new UploadRefusedException($"Version {version} can hold at most {Gib(settings.MaxVersionBytes)} across all its operating systems; this file would take it over.");
        }

        if (await db.Builds.AsNoTracking().AnyAsync(b => b.TitleId == titleId && b.Os == os && b.Version == version, cancellationToken).ConfigureAwait(false)
            || await db.BuildUploads.AsNoTracking().AnyAsync(u => u.TitleId == titleId && u.Os == os && u.Version == version && u.State != UploadState.Rejected, cancellationToken).ConfigureAwait(false))
        {
            throw new UploadRefusedException($"Version {version} for {os} already exists or is being uploaded. Published builds are never replaced; use a new version.");
        }

        BuildUpload upload;
        try
        {
            upload = new BuildUpload(Guid.NewGuid(), developer.Id, titleId, os, version, fileName, size, time.GetUtcNow());
            upload.Granted(time.GetUtcNow() + settings.GrantLifetime + BuildUpload.GrantMargin);
        }
        catch (ArgumentException ex)
        {
            throw new UploadRefusedException(ex.Message, ex);
        }

        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    db.BuildUploads.Add(upload);
                    await ledger.AppendAsync(Entry(upload, "build-upload.started", null, $"{os} {version}, {size} bytes", $"account:{accountId:D}"), ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            throw new UploadRefusedException($"Version {version} for {os} is already being uploaded.", ex);
        }

        var target = await store.GrantWriteAsync(upload.BlobName, settings.GrantLifetime, cancellationToken).ConfigureAwait(false);
        return Status(upload, settings, [], target);
    }

    /// <summary>Where the upload stands, with a fresh write grant while it's still pending.</summary>
    public async Task<UploadStatus> StatusAsync(Guid accountId, Guid uploadId, CancellationToken cancellationToken = default)
    {
        var store = Store();
        var settings = options.CurrentValue;
        var upload = await OwnAsync(accountId, uploadId, cancellationToken).ConfigureAwait(false);
        if (upload.State != UploadState.Pending)
        {
            return Status(upload, settings, [], null);
        }

        var blocks = await store.UncommittedBlocksAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);

        // Saved before the grant exists, so the record never says the blob is frozen while a grant is live.
        upload.Granted(time.GetUtcNow() + settings.GrantLifetime + BuildUpload.GrantMargin);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var target = await store.GrantWriteAsync(upload.BlobName, settings.GrantLifetime, cancellationToken).ConfigureAwait(false);
        return Status(upload, settings, [.. Complete(upload, settings, blocks)], target);
    }

    /// <summary>
    /// Commits the blocks. Missing or wrong-sized blocks leave the upload pending, so the uploader
    /// can send them again; a committed size that doesn't match rejects it.
    /// </summary>
    public async Task<UploadStatus> CompleteAsync(Guid accountId, Guid uploadId, CancellationToken cancellationToken = default)
    {
        var store = Store();
        var settings = options.CurrentValue;
        var upload = await OwnAsync(accountId, uploadId, cancellationToken).ConfigureAwait(false);
        if (upload.State != UploadState.Pending)
        {
            return Status(upload, settings, [], null);
        }

        var blocks = await store.UncommittedBlocksAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
        var count = BlockIds.CountFor(upload.DeclaredSize, settings.BlockSize);
        var good = Complete(upload, settings, blocks);
        if (good.Count != count)
        {
            throw new UploadRefusedException($"{count - good.Count} of {count} blocks are missing or the wrong size. Resume the upload to send them.");
        }

        var ids = Enumerable.Range(0, count).Select(BlockIds.For).ToList();
        var committed = await store.CommitAsync(upload.BlobName, ids, cancellationToken).ConfigureAwait(false);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var now = time.GetUtcNow();
                if (committed != upload.DeclaredSize)
                {
                    upload.Reject($"The file is {committed} bytes, not the {upload.DeclaredSize} declared.", now);
                    await ledger.AppendAsync(Entry(upload, "build-upload.state", UploadState.Pending, upload.RejectReason, $"account:{accountId:D}"), ct).ConfigureAwait(false);
                    return;
                }

                upload.MarkUploaded(now);
                await ledger.AppendAsync(Entry(upload, "build-upload.state", UploadState.Pending, $"{count} blocks committed", $"account:{accountId:D}"), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        if (upload.State == UploadState.Rejected)
        {
            await store.DeleteAsync(upload.BlobName, CancellationToken.None).ConfigureAwait(false);
        }

        return Status(upload, settings, [], null);
    }

    /// <summary>The unsigned manifest event for the developer's signer (NIP-07), once the upload is hashed (#107).</summary>
    public async Task<ManifestTemplate> ManifestTemplateAsync(Guid accountId, Guid uploadId, CancellationToken cancellationToken = default)
    {
        var upload = await OwnAsync(accountId, uploadId, cancellationToken).ConfigureAwait(false);
        if (upload.State != UploadState.Scanning || upload.Sha256 is null || upload.ManifestJson is not null)
        {
            throw new UploadRefusedException("This upload isn't waiting for a signed manifest.");
        }

        var host = Signing().Host ?? throw new UploadRefusedException("Manifests can't be signed right now.");
        var (tags, content) = BuildManifest.Template(host, upload);
        return new ManifestTemplate(BuildManifest.Kind, time.GetUtcNow().ToUnixTimeSeconds(), tags, content);
    }

    /// <summary>
    /// Takes the developer's signed manifest (#107). One that isn't valid for this build or isn't
    /// signed by their pinned key is refused and changes nothing; a valid one whose file isn't the
    /// uploaded bytes rejects the upload.
    /// </summary>
    public async Task<UploadStatus> SubmitManifestAsync(Guid accountId, Guid uploadId, string eventJson, CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue;
        var upload = await OwnAsync(accountId, uploadId, cancellationToken).ConfigureAwait(false);
        if (upload.State != UploadState.Scanning || upload.Sha256 is null || upload.ManifestJson is not null)
        {
            throw new UploadRefusedException("This upload isn't waiting for a signed manifest.");
        }

        Payouts.Signed.NostrEvent manifest;
        try
        {
            manifest = Payouts.Signed.NostrEvent.Parse(eventJson);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or ArgumentException)
        {
            throw new UploadRefusedException("That isn't a Nostr event.", ex);
        }

        var signing = Signing();
        var host = signing.Host ?? throw new UploadRefusedException("Manifests can't be checked right now.");
        var (pubKey, refusal) = await signing.CurrentKeyAsync(upload.DeveloperId, cancellationToken).ConfigureAwait(false);
        if (pubKey is null)
        {
            throw new UploadRefusedException(refusal!);
        }

        var (result, reason) = BuildManifest.Check(manifest, host, pubKey, upload);
        switch (result)
        {
            case ManifestCheck.Valid:
                await unitOfWork.ExecuteAsync(
                    async ct =>
                    {
                        upload.AttachManifest(manifest.ToJson());
                        await ledger.AppendAsync(Entry(upload, "build-upload.manifest", upload.State, $"signed manifest {manifest.Id} by {manifest.PubKey}", $"account:{accountId:D}"), ct).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            case ManifestCheck.BytesDiffer:
                await RejectAsync(upload, reason, $"account:{accountId:D}", violation: true, cancellationToken).ConfigureAwait(false);
                if (services.GetService<IQuarantineStore>() is { } store)
                {
                    await store.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
                }

                break;
            default:
                throw new UploadRefusedException(reason);
        }

        return Status(upload, settings, [], null);
    }

    private Payouts.Signed.PayoutConfigs Signing() =>
        services.GetService<Payouts.Signed.PayoutConfigs>() ?? throw new UploadRefusedException("Manifests can't be checked right now.");

    /// <summary>Rejects uploads left pending past <see cref="UploadOptions.AbandonAfter"/> and deletes their blocks.</summary>
    public async Task<int> AbandonStaleAsync(CancellationToken cancellationToken = default)
    {
        if (services.GetService<IQuarantineStore>() is not { } store)
        {
            return 0;
        }

        var cutoff = time.GetUtcNow() - options.CurrentValue.AbandonAfter;
        var stale = await db.BuildUploads.Where(u => u.State == UploadState.Pending && u.CreatedAt < cutoff).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var upload in stale)
        {
            await RejectAsync(upload, "The upload wasn't finished in time.", "system", cancellationToken: cancellationToken).ConfigureAwait(false);
            await store.DeleteAsync(upload.BlobName, cancellationToken).ConfigureAwait(false);
        }

        return stale.Count;
    }

    /// <summary>Rejects an upload that isn't final, with a ledger row. Used by every later check (#105 to #107).</summary>
    public Task RejectAsync(BuildUpload upload, string reason, string actor, bool violation = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        var previous = upload.State;
        return unitOfWork.ExecuteAsync(
            async ct =>
            {
                upload.Reject(reason, time.GetUtcNow(), violation);
                await ledger.AppendAsync(Entry(upload, "build-upload.state", previous, upload.RejectReason, actor), ct).ConfigureAwait(false);
                LogRejected(logger, upload.Id, upload.RejectReason!);
            },
            cancellationToken);
    }

    /// <summary>A ledger row for an upload's change to its current state.</summary>
    internal LedgerEntry Entry(BuildUpload upload, string type, UploadState? previous, string? reason, string actor) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = upload.Id.ToString("D"),
        PreviousState = previous?.ToString(),
        NextState = upload.State.ToString(),
        Source = "uploads",
        Actor = actor,
        Reason = reason is null || reason.Length <= LedgerEntry.MaxReasonLength ? reason : reason[..LedgerEntry.MaxReasonLength],
        CorrelationId = Correlation(upload),
    };

    private static string Correlation(BuildUpload upload) => $"upload-{upload.Id:N}";

    private IQuarantineStore Store() =>
        services.GetService<IQuarantineStore>() ?? throw new UploadRefusedException("Build uploads aren't available right now.");

    private async Task<BuildUpload> OwnAsync(Guid accountId, Guid uploadId, CancellationToken cancellationToken) =>
        await (
                from upload in db.BuildUploads
                join developer in db.Developers on upload.DeveloperId equals developer.Id
                where upload.Id == uploadId && developer.AccountId == accountId
                select upload)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
        ?? throw new UploadRefusedException("No such upload.");

    // The blocks that are present at the size their position needs.
    private static List<string> Complete(BuildUpload upload, UploadOptions settings, IReadOnlyDictionary<string, long> blocks)
    {
        var count = BlockIds.CountFor(upload.DeclaredSize, settings.BlockSize);
        var good = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var expected = i < count - 1 ? settings.BlockSize : upload.DeclaredSize - (settings.BlockSize * (count - 1));
            var id = BlockIds.For(i);
            if (blocks.TryGetValue(id, out var size) && size == expected)
            {
                good.Add(id);
            }
        }

        return good;
    }

    private static UploadStatus Status(BuildUpload upload, UploadOptions settings, IReadOnlyCollection<string> uploaded, UploadTarget? target) =>
        new(upload.Id, upload.State, upload.RejectReason, upload.DeclaredSize, settings.BlockSize, BlockIds.CountFor(upload.DeclaredSize, settings.BlockSize), uploaded, target);

    private static string Gib(long bytes) => $"{bytes / (1024 * 1024 * 1024)} GiB";

    [LoggerMessage(Level = LogLevel.Information, Message = "Build upload {UploadId} rejected: {Reason}.")]
    private static partial void LogRejected(ILogger logger, Guid uploadId, string reason);
}
