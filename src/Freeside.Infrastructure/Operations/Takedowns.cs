using System.Text.Json;
using System.Text.RegularExpressions;
using Freeside.Core.Catalog;
using Freeside.Core.Email;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
using Freeside.Core.Orders;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Operations;

public enum TakedownAction
{
    Placed = 1,
    Lifted = 2,
}

/// <summary>The only reasons a build's bytes may be blocked (ADR 0016). Nothing else qualifies.</summary>
public enum BlockCode
{
    /// <summary>A scanner flags the published file and an operator confirmed it isn't a false positive.</summary>
    ConfirmedScanHit = 1,

    /// <summary>A report of malicious behavior that an operator reproduced or otherwise confirmed.</summary>
    ConfirmedReport = 2,
}

/// <summary>An operator holding a title off sale, or lifting the hold. Insert-only; the latest row per title counts.</summary>
public sealed class TitleHoldRecord
{
    public long Id { get; set; }

    public Guid TitleId { get; set; }

    public TakedownAction Action { get; set; }

    public string OperatorId { get; set; } = "";

    public string Reason { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>An operator blocking a build's bytes as malware, or unblocking them. Insert-only; the latest row per hash counts.</summary>
public sealed class ArtifactBlockRecord
{
    public long Id { get; set; }

    public string ArtifactSha256 { get; set; } = "";

    /// <summary>The build the operator named. Every build with the same bytes is blocked with it.</summary>
    public Guid BuildId { get; set; }

    public TakedownAction Action { get; set; }

    public BlockCode? Code { get; set; }

    public string OperatorId { get; set; } = "";

    public string Reason { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

internal sealed class TitleHoldConfiguration : IEntityTypeConfiguration<TitleHoldRecord>
{
    public void Configure(EntityTypeBuilder<TitleHoldRecord> entity)
    {
        entity.ToTable("title_holds", t => t.HasCheckConstraint("ck_title_holds_action", "action IN ('Placed', 'Lifted')"));
        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).UseIdentityAlwaysColumn();
        entity.Property(r => r.Action).HasConversion<string>().HasMaxLength(16);
        entity.Property(r => r.OperatorId).HasMaxLength(64);
        entity.Property(r => r.Reason).HasMaxLength(LedgerEntry.MaxReasonLength);
        entity.HasIndex(r => new { r.TitleId, r.Id });
        entity.HasOne<Title>().WithMany().HasForeignKey(r => r.TitleId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ArtifactBlockConfiguration : IEntityTypeConfiguration<ArtifactBlockRecord>
{
    public void Configure(EntityTypeBuilder<ArtifactBlockRecord> entity)
    {
        entity.ToTable("artifact_blocks", t =>
        {
            t.HasCheckConstraint("ck_artifact_blocks_action", "action IN ('Placed', 'Lifted')");

            // A block always names one of the two codes; an unblock never does (ADR 0016).
            t.HasCheckConstraint("ck_artifact_blocks_code", "(action = 'Placed' AND code IN ('ConfirmedScanHit', 'ConfirmedReport')) OR (action = 'Lifted' AND code IS NULL)");
        });
        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).UseIdentityAlwaysColumn();
        entity.Property(r => r.ArtifactSha256).HasMaxLength(64).IsFixedLength();
        entity.Property(r => r.Action).HasConversion<string>().HasMaxLength(16);
        entity.Property(r => r.Code).HasConversion<string>().HasMaxLength(32);
        entity.Property(r => r.OperatorId).HasMaxLength(64);
        entity.Property(r => r.Reason).HasMaxLength(LedgerEntry.MaxReasonLength);
        entity.HasIndex(r => new { r.ArtifactSha256, r.Id });
        entity.HasOne<Build>().WithMany().HasForeignKey(r => r.BuildId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>A takedown the operator can't make as asked. The message is safe to show them.</summary>
public sealed class TakedownRefusedException(string message) : Exception(message);

public sealed record ActiveHold(Guid TitleId, string Title, string Developer, string OperatorId, string Reason, DateTimeOffset Since);

public sealed record ActiveBlock(string Sha256, Guid BuildId, string Title, string FileName, string Version, BlockCode Code, string OperatorId, string Reason, DateTimeOffset Since);

/// <summary>
/// Operator takedowns (#249, ADR 0016). A <b>hold</b> takes a title off sale until an operator
/// lifts it; owners keep everything (P3). A <b>block</b> is the one exception to P3: the bytes of
/// a build confirmed to be malware stop being served to anyone, every owner is told the file's
/// SHA-256, and the record and checksum stay. Both are insert-only rows and ledger rows with the
/// operator's identity and reason, and both can be undone.
/// </summary>
public sealed partial class Takedowns(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOutbox outbox,
    TimeProvider time,
    ILogger<Takedowns> logger)
{
    public const string HoldEntryType = "takedown.title-hold";
    public const string BlockEntryType = "takedown.artifact-block";
    public const string EmailMessageType = "takedown.email";

    /// <summary>Whether an operator hold keeps <paramref name="titleId"/> off sale.</summary>
    public static async Task<bool> HeldAsync(FreesideDbContext db, Guid titleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var latest = await db.Set<TitleHoldRecord>().AsNoTracking().Where(r => r.TitleId == titleId)
            .OrderByDescending(r => r.Id).Select(r => (TakedownAction?)r.Action).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return latest == TakedownAction.Placed;
    }

    /// <summary>Of <paramref name="hashes"/>, those blocked as malware now.</summary>
    public static async Task<HashSet<string>> BlockedAsync(FreesideDbContext db, IReadOnlyCollection<string> hashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(hashes);
        if (hashes.Count == 0)
        {
            return [];
        }

        var latest = await db.Set<ArtifactBlockRecord>().AsNoTracking()
            .Where(r => hashes.Contains(r.ArtifactSha256))
            .GroupBy(r => r.ArtifactSha256)
            .Select(g => g.OrderByDescending(r => r.Id).First())
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. latest.Where(r => r.Action == TakedownAction.Placed).Select(r => r.ArtifactSha256)];
    }

    public async Task<IReadOnlyList<ActiveHold>> HoldsAsync(CancellationToken cancellationToken = default)
    {
        var latest = await db.Set<TitleHoldRecord>().AsNoTracking()
            .GroupBy(r => r.TitleId).Select(g => g.OrderByDescending(r => r.Id).First())
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var placed = latest.Where(r => r.Action == TakedownAction.Placed).ToList();
        var ids = placed.Select(r => r.TitleId).ToList();
        var titles = await (
                from title in db.Titles.AsNoTracking()
                where ids.Contains(title.Id)
                join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                select new { title.Id, title.Name, Developer = developer.DisplayName })
            .ToDictionaryAsync(t => t.Id, cancellationToken).ConfigureAwait(false);
        return [.. placed.OrderBy(r => r.At).Select(r => new ActiveHold(r.TitleId, titles[r.TitleId].Name, titles[r.TitleId].Developer, r.OperatorId, r.Reason, r.At))];
    }

    public async Task<IReadOnlyList<ActiveBlock>> BlocksAsync(CancellationToken cancellationToken = default)
    {
        var latest = await db.Set<ArtifactBlockRecord>().AsNoTracking()
            .GroupBy(r => r.ArtifactSha256).Select(g => g.OrderByDescending(r => r.Id).First())
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var placed = latest.Where(r => r.Action == TakedownAction.Placed).ToList();
        var ids = placed.Select(r => r.BuildId).ToList();
        var builds = await (
                from build in db.Builds.AsNoTracking()
                where ids.Contains(build.Id)
                join title in db.Titles.AsNoTracking() on build.TitleId equals title.Id
                select new { build.Id, build.FileName, build.Version, Title = title.Name })
            .ToDictionaryAsync(b => b.Id, cancellationToken).ConfigureAwait(false);
        return [.. placed.OrderBy(r => r.At).Select(r =>
        {
            var b = builds[r.BuildId];
            return new ActiveBlock(r.ArtifactSha256, r.BuildId, b.Title, b.FileName, b.Version, r.Code!.Value, r.OperatorId, r.Reason, r.At);
        })];
    }

    /// <summary>
    /// Finds a title by its ID or <c>developer-slug/title-slug</c> (as in its store URL), and takes
    /// it off sale until an operator lifts the hold. Owners keep their copies (P3).
    /// </summary>
    public async Task<Guid> HoldAsync(string titleRef, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        reason = Reason(reason);
        var titleId = await FindTitleAsync(titleRef, cancellationToken).ConfigureAwait(false);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                await LockTitleAsync(titleId, ct).ConfigureAwait(false);
                if (await HeldAsync(db, titleId, ct).ConfigureAwait(false))
                {
                    throw new TakedownRefusedException("That title is already on hold.");
                }

                await PlaceHoldAsync(titleId, operatorId, reason, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        LogHeld(logger, titleId, operatorId);
        return titleId;
    }

    /// <summary>Ends a hold. The title stays off sale until its developer lists it again.</summary>
    public async Task LiftHoldAsync(Guid titleId, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        reason = Reason(reason);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                await LockTitleAsync(titleId, ct).ConfigureAwait(false);
                if (!await HeldAsync(db, titleId, ct).ConfigureAwait(false))
                {
                    throw new TakedownRefusedException("That title isn't on hold.");
                }

                var now = time.GetUtcNow();
                var record = new TitleHoldRecord { TitleId = titleId, Action = TakedownAction.Lifted, OperatorId = operatorId, Reason = reason, At = now };
                db.Add(record);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await ledger.AppendAsync(Entry(HoldEntryType, "title", titleId.ToString("D"), "Held", "Lifted", operatorId, reason, now), ct).ConfigureAwait(false);
                Email(new TakedownEmail(TakedownEmailKind.DeveloperHoldLifted, record.Id, null));
            },
            cancellationToken).ConfigureAwait(false);
        LogLifted(logger, titleId, operatorId);
    }

    /// <summary>
    /// Blocks the bytes of a build, named by its ID or SHA-256, as confirmed malware (ADR 0016):
    /// no library shows them, no download serves them, no upload republishes them. Puts the title
    /// on hold too, and emails every owner the file's SHA-256 so they can delete their copy.
    /// </summary>
    public async Task<string> BlockAsync(string buildRef, BlockCode code, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(code))
        {
            throw new TakedownRefusedException("Choose why: a confirmed scan hit or a confirmed report. Nothing else allows a block.");
        }

        reason = Reason(reason);
        var build = await FindBuildAsync(buildRef, cancellationToken).ConfigureAwait(false);
        var owners = 0;
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                // The same lock a download takes, so none starts between the block and its commit.
                var sameBytes = await db.Builds.AsNoTracking().Where(b => b.ArtifactSha256 == build.ArtifactSha256).ToListAsync(ct).ConfigureAwait(false);
                foreach (var b in sameBytes.OrderBy(b => b.Id))
                {
                    await Catalog.BuildRetention.LockAsync(db, b.Id, ct).ConfigureAwait(false);
                }

                if ((await BlockedAsync(db, [build.ArtifactSha256], ct).ConfigureAwait(false)).Count > 0)
                {
                    throw new TakedownRefusedException("Those bytes are already blocked.");
                }

                var now = time.GetUtcNow();
                var record = new ArtifactBlockRecord { ArtifactSha256 = build.ArtifactSha256, BuildId = build.Id, Action = TakedownAction.Placed, Code = code, OperatorId = operatorId, Reason = reason, At = now };
                db.Add(record);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await ledger.AppendAsync(Entry(BlockEntryType, "build", build.Id.ToString("D"), "Available", "Blocked", operatorId, $"{code}: {reason}", now, build.ArtifactSha256), ct).ConfigureAwait(false);

                // Every title that carries these bytes comes off sale.
                foreach (var titleId in sameBytes.Select(b => b.TitleId).Distinct().Order())
                {
                    await LockTitleAsync(titleId, ct).ConfigureAwait(false);
                    if (!await HeldAsync(db, titleId, ct).ConfigureAwait(false))
                    {
                        await PlaceHoldAsync(titleId, operatorId, $"Build blocked as malware ({code}): {reason}", ct).ConfigureAwait(false);
                    }
                }

                var accounts = await OwnersAsync(sameBytes, ct).ConfigureAwait(false);
                foreach (var account in accounts)
                {
                    Email(new TakedownEmail(TakedownEmailKind.OwnerBlocked, record.Id, account));
                }

                Email(new TakedownEmail(TakedownEmailKind.DeveloperBlocked, record.Id, null));
                owners = accounts.Count;
            },
            cancellationToken).ConfigureAwait(false);
        LogBlocked(logger, build.ArtifactSha256, code, operatorId, owners);
        return build.ArtifactSha256;
    }

    /// <summary>Undoes a block found to be wrong. Owners get the file back; any title hold stays until lifted.</summary>
    public async Task UnblockAsync(string sha256, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        reason = Reason(reason);
        sha256 = (sha256 ?? "").Trim().ToLowerInvariant();
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var latest = await db.Set<ArtifactBlockRecord>().AsNoTracking().Where(r => r.ArtifactSha256 == sha256)
                    .OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (latest is not { Action: TakedownAction.Placed })
                {
                    throw new TakedownRefusedException("Those bytes aren't blocked.");
                }

                var now = time.GetUtcNow();
                db.Add(new ArtifactBlockRecord { ArtifactSha256 = sha256, BuildId = latest.BuildId, Action = TakedownAction.Lifted, OperatorId = operatorId, Reason = reason, At = now });
                await ledger.AppendAsync(Entry(BlockEntryType, "build", latest.BuildId.ToString("D"), "Blocked", "Available", operatorId, reason, now, sha256), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        LogUnblocked(logger, sha256, operatorId);
    }

    private async Task PlaceHoldAsync(Guid titleId, string operatorId, string reason, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var title = await db.Titles.SingleAsync(t => t.Id == titleId, ct).ConfigureAwait(false);
        if (title.Status is TitleStatus.Listed or TitleStatus.Held)
        {
            var before = title.Status;
            title.Delist(now);
            await ledger.AppendAsync(Entry("title.status", "title", titleId.ToString("D"), before.ToString(), title.Status.ToString(), operatorId, "Operator hold: " + reason, now), ct).ConfigureAwait(false);
        }

        var record = new TitleHoldRecord { TitleId = titleId, Action = TakedownAction.Placed, OperatorId = operatorId, Reason = reason, At = now };
        db.Add(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await ledger.AppendAsync(Entry(HoldEntryType, "title", titleId.ToString("D"), "Open", "Held", operatorId, reason, now), ct).ConfigureAwait(false);
        Email(new TakedownEmail(TakedownEmailKind.DeveloperHeld, record.Id, null));
    }

    private async Task<List<Guid>> OwnersAsync(List<Build> builds, CancellationToken ct)
    {
        // Owners whose entitlement covers one of these builds, revoked ones included: they may
        // still have the file. Guests have no address; their library shows the notice.
        var found = new HashSet<Guid>();
        foreach (var build in builds)
        {
            var accounts = await db.Entitlements.AsNoTracking()
                .Where(e => e.TitleId == build.TitleId && e.HolderKind == HolderKind.Account
                    && (e.VersionScope == OrderLine.AllVersions || e.VersionScope == build.Version))
                .Select(e => e.HolderId).Distinct()
                .ToListAsync(ct).ConfigureAwait(false);
            found.UnionWith(accounts.Select(a => Guid.TryParse(a, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty));
        }

        return [.. found.Order()];
    }

    private async Task<Guid> FindTitleAsync(string titleRef, CancellationToken ct)
    {
        titleRef = (titleRef ?? "").Trim().Trim('/');
        if (Guid.TryParse(titleRef, out var id))
        {
            return await db.Titles.AsNoTracking().AnyAsync(t => t.Id == id, ct).ConfigureAwait(false)
                ? id
                : throw new TakedownRefusedException("No title has that ID.");
        }

        var parts = titleRef.Split('/');
        if (parts.Length == 2)
        {
            var found = await (
                    from title in db.Titles.AsNoTracking()
                    join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                    where developer.Slug == parts[0] && title.Slug == parts[1]
                    select (Guid?)title.Id)
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (found is { } titleId)
            {
                return titleId;
            }
        }

        throw new TakedownRefusedException("Name the title by its ID or as developer/title, the way its store address shows it.");
    }

    private async Task<Build> FindBuildAsync(string buildRef, CancellationToken ct)
    {
        buildRef = (buildRef ?? "").Trim();
        if (Guid.TryParse(buildRef, out var id))
        {
            return await db.Builds.AsNoTracking().SingleOrDefaultAsync(b => b.Id == id, ct).ConfigureAwait(false)
                ?? throw new TakedownRefusedException("No build has that ID.");
        }

        if (Sha256().IsMatch(buildRef))
        {
            var sha = buildRef.ToLowerInvariant();
            return await db.Builds.AsNoTracking().Where(b => b.ArtifactSha256 == sha).OrderBy(b => b.CreatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false)
                ?? throw new TakedownRefusedException("No build has that SHA-256.");
        }

        throw new TakedownRefusedException("Name the build by its ID or its SHA-256.");
    }

    // Serializes holds, lifts, listing and DMCA reinstatement of one title.
    private Task LockTitleAsync(Guid titleId, CancellationToken ct) => LockTitleAsync(db, titleId, ct);

    internal static Task LockTitleAsync(FreesideDbContext db, Guid titleId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({titleId.ToString("D")}, 249))", ct);

    private static string Truncate(string text) => text.Length > LedgerEntry.MaxReasonLength ? text[..LedgerEntry.MaxReasonLength] : text;

    private static string Reason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new TakedownRefusedException("Give a reason. It goes on the ledger with your name.");
        }

        return Truncate(reason.Trim());
    }

    private void Email(TakedownEmail email) =>
        outbox.Add(EmailMessageType, JsonSerializer.Serialize(email), $"takedown-{email.Kind}-{email.RecordId}");

    private static LedgerEntry Entry(string type, string subjectType, string subjectId, string before, string next, string actor, string reason, DateTimeOffset now, string? sha = null) => new()
    {
        OccurredAt = now,
        EntryType = type,
        SubjectType = subjectType,
        SubjectId = subjectId,
        PreviousState = before,
        NextState = next,
        Source = "operator-console",
        Actor = actor,
        Reason = Truncate(sha is null ? reason : $"{reason} (sha256 {sha})"),
        CorrelationId = $"takedown-{Guid.NewGuid():N}",
    };

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Title {TitleId} put on hold by {OperatorId}.")]
    private static partial void LogHeld(ILogger logger, Guid titleId, string operatorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Hold on title {TitleId} lifted by {OperatorId}.")]
    private static partial void LogLifted(ILogger logger, Guid titleId, string operatorId);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Artifact sha256/{Sha256} blocked as malware ({Code}) by {OperatorId}; {Owners} owners notified.")]
    private static partial void LogBlocked(ILogger logger, string sha256, BlockCode code, string operatorId, int owners);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Artifact sha256/{Sha256} unblocked by {OperatorId}.")]
    private static partial void LogUnblocked(ILogger logger, string sha256, string operatorId);

    internal enum TakedownEmailKind
    {
        OwnerBlocked = 1,
        DeveloperBlocked = 2,
        DeveloperHeld = 3,
        DeveloperHoldLifted = 4,
    }

    /// <summary>What to send. Addresses and wording are looked up when sent, so none sit in the outbox.</summary>
    internal sealed record TakedownEmail(TakedownEmailKind Kind, long RecordId, Guid? AccountId);
}

/// <summary>Sends takedown emails (#249). Only to confirmed addresses.</summary>
internal sealed class TakedownEmailHandler(FreesideDbContext db, IEmailSender sender) : IOutboxHandler
{
    public string MessageType => Takedowns.EmailMessageType;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var email = JsonSerializer.Deserialize<Takedowns.TakedownEmail>(message.Payload) ?? throw new InvalidOperationException("Empty takedown email.");
        var (titleId, subject, body) = email.Kind switch
        {
            Takedowns.TakedownEmailKind.OwnerBlocked or Takedowns.TakedownEmailKind.DeveloperBlocked => await BlockedAsync(email, cancellationToken).ConfigureAwait(false),
            _ => await HoldAsync(email, cancellationToken).ConfigureAwait(false),
        };
        var to = email.AccountId is { } account
            ? await db.Users.AsNoTracking().Where(u => u.Id == account && u.EmailConfirmed && u.Email != null).Select(u => u.Email).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : await (
                    from title in db.Titles.AsNoTracking()
                    join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                    join user in db.Users.AsNoTracking() on developer.AccountId equals user.Id
                    where title.Id == titleId && user.EmailConfirmed && user.Email != null
                    select user.Email)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (to is not null)
        {
            await sender.SendAsync(new EmailMessage(to, "Freeside: " + subject, body), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(Guid TitleId, string Subject, string Body)> BlockedAsync(Takedowns.TakedownEmail email, CancellationToken ct)
    {
        var block = await db.Set<ArtifactBlockRecord>().AsNoTracking().SingleAsync(r => r.Id == email.RecordId, ct).ConfigureAwait(false);
        var build = await db.Builds.AsNoTracking().SingleAsync(b => b.Id == block.BuildId, ct).ConfigureAwait(false);
        var title = await db.Titles.AsNoTracking().Where(t => t.Id == build.TitleId).Select(t => t.Name).SingleAsync(ct).ConfigureAwait(false);
        if (email.Kind == Takedowns.TakedownEmailKind.OwnerBlocked)
        {
            return (build.TitleId, $"Delete a {title} download: it contains malware", $"""
                Freeside confirmed that a file you may have downloaded for {title} contains malware, so we have stopped serving it.

                File: {build.FileName} (version {build.Version})
                SHA-256: {block.ArtifactSha256}

                If you have this file, delete it and don't run it. If you already ran it, scan your computer with up-to-date security software. You can check a file's SHA-256 with "sha256sum" on Linux, "shasum -a 256" on macOS or "certutil -hashfile <file> SHA256" on Windows.

                You still own {title}. Other builds stay in your library, and a safe build will appear there if the developer publishes one.
                """);
        }

        return (build.TitleId, $"A build of {title} was blocked as malware", $"""
            Freeside confirmed that a published build of {title} contains malware ({block.Code}), so it is no longer served to anyone and the title is off sale while we look into it. Owners were told the file's SHA-256 and asked to delete it.

            File: {build.FileName} (version {build.Version})
            SHA-256: {block.ArtifactSha256}

            If your account or build pipeline may have been compromised, secure it and rotate your keys, then reply to this email. If you believe this is a mistake, reply with the evidence.
            """);
    }

    private async Task<(Guid TitleId, string Subject, string Body)> HoldAsync(Takedowns.TakedownEmail email, CancellationToken ct)
    {
        var hold = await db.Set<TitleHoldRecord>().AsNoTracking().SingleAsync(r => r.Id == email.RecordId, ct).ConfigureAwait(false);
        var title = await db.Titles.AsNoTracking().Where(t => t.Id == hold.TitleId).Select(t => t.Name).SingleAsync(ct).ConfigureAwait(false);
        return email.Kind == Takedowns.TakedownEmailKind.DeveloperHeld
            ? (hold.TitleId, $"{title} is off sale for review", $"""
                Freeside has taken {title} off sale while it reviews a problem. Everyone who already bought it keeps their copy.

                Reason: {hold.Reason}

                Reply to this email if you have questions or evidence to add.
                """)
            : (hold.TitleId, $"The review of {title} is over", $"""
                Freeside has ended its review of {title}. You can list it again from your developer dashboard.

                Note: {hold.Reason}
                """);
    }
}
