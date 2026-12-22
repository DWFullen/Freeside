using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Catalog;

public enum BuildRetentionAction
{
    Withdrawn = 1,
    Restored = 2,
}

/// <summary>A developer withdrawing or restoring a build. Rows are never changed; the latest one per build counts.</summary>
public sealed class BuildRetentionRecord
{
    public long Id { get; set; }

    public Guid BuildId { get; set; }

    public BuildRetentionAction Action { get; set; }

    public string Actor { get; set; } = "";

    public string? Reason { get; set; }

    public DateTimeOffset At { get; set; }
}

internal sealed class BuildRetentionConfiguration : IEntityTypeConfiguration<BuildRetentionRecord>
{
    public void Configure(EntityTypeBuilder<BuildRetentionRecord> entity)
    {
        entity.ToTable("build_retention", t => t.HasCheckConstraint("ck_build_retention_action", "action IN ('Withdrawn', 'Restored')"));
        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).UseIdentityAlwaysColumn();
        entity.Property(r => r.Action).HasConversion<string>().HasMaxLength(16);
        entity.Property(r => r.Actor).HasMaxLength(64);
        entity.Property(r => r.Reason).HasMaxLength(500);
        entity.HasIndex(r => new { r.BuildId, r.Id });
        entity.HasOne<Build>().WithMany().HasForeignKey(r => r.BuildId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>Why a build can't be withdrawn or restored. <see cref="Exception.Message"/> is safe to show.</summary>
public sealed class BuildRetentionRefusedException : Exception
{
    public BuildRetentionRefusedException()
    {
    }

    public BuildRetentionRefusedException(string message)
        : base(message)
    {
    }

    public BuildRetentionRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A published build as the developer sees it on the builds page.</summary>
public sealed record PublishedBuild(Guid Id, string Title, BuildOs Os, string Version, string FileName, DateTimeOffset CreatedAt, bool Current, int Downloads, DateTimeOffset? WithdrawnAt, DateTimeOffset? RestorableUntil);

/// <summary>
/// Build retention (#103; project.md §7, AGENTS.md §5.2). Builds and their bytes are never
/// overwritten or deleted: the table is insert-only and artifacts are content-addressed under a
/// bucket lock. Every build stays available to owners, so owners can always reach older versions.
/// The one exception is explicit: a developer may <b>withdraw</b> a build that is not the current
/// one for its OS and that no owner ever downloaded. That hides it from libraries and downloads,
/// can be undone for <see cref="Grace"/>, and is a ledger row each way. After the grace period the
/// withdrawal is final. A build anyone downloaded can never be withdrawn.
/// </summary>
public sealed class BuildRetention(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, TimeProvider time)
{
    public const string EntryType = "build.retention";

    public static readonly TimeSpan Grace = TimeSpan.FromDays(30);

    /// <summary>Of <paramref name="buildIds"/>, those currently withdrawn.</summary>
    public Task<HashSet<Guid>> WithdrawnAsync(IReadOnlyCollection<Guid> buildIds, CancellationToken cancellationToken = default) =>
        WithdrawnAsync(db, buildIds, cancellationToken);

    internal static async Task<HashSet<Guid>> WithdrawnAsync(FreesideDbContext db, IReadOnlyCollection<Guid> buildIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buildIds);
        if (buildIds.Count == 0)
        {
            return [];
        }

        var latest = await db.Set<BuildRetentionRecord>().AsNoTracking()
            .Where(r => buildIds.Contains(r.BuildId))
            .GroupBy(r => r.BuildId)
            .Select(g => g.OrderByDescending(r => r.Id).First())
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. latest.Where(r => r.Action == BuildRetentionAction.Withdrawn).Select(r => r.BuildId)];
    }

    /// <summary>Serializes a download and a withdrawal of the same build, inside the caller's transaction.</summary>
    internal Task LockAsync(Guid buildId, CancellationToken cancellationToken) => LockAsync(db, buildId, cancellationToken);

    internal static Task LockAsync(FreesideDbContext db, Guid buildId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({buildId.ToString("D")}, 103))", cancellationToken);

    public async Task<IReadOnlyList<PublishedBuild>> ForDeveloperAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var builds = await (
                from build in db.Builds.AsNoTracking()
                join title in db.Titles.AsNoTracking() on build.TitleId equals title.Id
                where title.DeveloperId == developerId
                select new { Build = build, Title = title.Name })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = builds.Select(b => b.Build.Id).ToList();
        var downloads = await db.Downloads.AsNoTracking().Where(d => ids.Contains(d.BuildId))
            .GroupBy(d => d.BuildId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken).ConfigureAwait(false);
        var latest = await db.Set<BuildRetentionRecord>().AsNoTracking()
            .Where(r => ids.Contains(r.BuildId))
            .GroupBy(r => r.BuildId)
            .Select(g => g.OrderByDescending(r => r.Id).First())
            .ToDictionaryAsync(r => r.BuildId, cancellationToken).ConfigureAwait(false);
        var withdrawn = latest.Values.Where(r => r.Action == BuildRetentionAction.Withdrawn).Select(r => r.BuildId).ToHashSet();
        var current = builds.Where(b => !withdrawn.Contains(b.Build.Id))
            .GroupBy(b => (b.Build.TitleId, b.Build.Os))
            .Select(g => g.OrderByDescending(b => b.Build.CreatedAt).First().Build.Id)
            .ToHashSet();
        var now = time.GetUtcNow();
        return [.. builds
            .OrderBy(b => b.Title, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Build.Os).ThenByDescending(b => b.Build.CreatedAt)
            .Select(b =>
            {
                var w = withdrawn.Contains(b.Build.Id) ? latest[b.Build.Id].At : (DateTimeOffset?)null;
                return new PublishedBuild(
                    b.Build.Id, b.Title, b.Build.Os, b.Build.Version, b.Build.FileName, b.Build.CreatedAt,
                    current.Contains(b.Build.Id), downloads.GetValueOrDefault(b.Build.Id), w,
                    w is { } at && at + Grace > now ? at + Grace : null);
            })];
    }

    public Task WithdrawAsync(Guid developerId, Guid buildId, string actor, string? reason, CancellationToken cancellationToken = default) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var build = await OwnedAsync(developerId, buildId, ct).ConfigureAwait(false);
                await LockAsync(buildId, ct).ConfigureAwait(false);
                if ((await WithdrawnAsync([buildId], ct).ConfigureAwait(false)).Count > 0)
                {
                    throw new BuildRetentionRefusedException("That build is already withdrawn.");
                }

                if (await db.Downloads.AnyAsync(d => d.BuildId == buildId, ct).ConfigureAwait(false))
                {
                    throw new BuildRetentionRefusedException("Owners have downloaded this build, so it stays available to them for good.");
                }

                var siblings = await db.Builds.AsNoTracking().Where(b => b.TitleId == build.TitleId && b.Os == build.Os).ToListAsync(ct).ConfigureAwait(false);
                var withdrawn = await WithdrawnAsync([.. siblings.Select(b => b.Id)], ct).ConfigureAwait(false);
                var current = siblings.Where(b => !withdrawn.Contains(b.Id)).OrderByDescending(b => b.CreatedAt).First();
                if (current.Id == buildId)
                {
                    throw new BuildRetentionRefusedException("This is the current build for its operating system. Publish a newer one first.");
                }

                await RecordAsync(build, BuildRetentionAction.Withdrawn, actor, reason, ct).ConfigureAwait(false);
            },
            cancellationToken);

    public Task RestoreAsync(Guid developerId, Guid buildId, string actor, CancellationToken cancellationToken = default) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var build = await OwnedAsync(developerId, buildId, ct).ConfigureAwait(false);
                await LockAsync(buildId, ct).ConfigureAwait(false);
                var latest = await db.Set<BuildRetentionRecord>().AsNoTracking().Where(r => r.BuildId == buildId)
                    .OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (latest is not { Action: BuildRetentionAction.Withdrawn })
                {
                    throw new BuildRetentionRefusedException("That build isn't withdrawn.");
                }

                if (latest.At + Grace <= time.GetUtcNow())
                {
                    throw new BuildRetentionRefusedException("The 30 days to restore this build have passed. Upload it again as a new build.");
                }

                await RecordAsync(build, BuildRetentionAction.Restored, actor, null, ct).ConfigureAwait(false);
            },
            cancellationToken);

    private async Task<Build> OwnedAsync(Guid developerId, Guid buildId, CancellationToken ct) =>
        await (
                from build in db.Builds.AsNoTracking()
                join title in db.Titles.AsNoTracking() on build.TitleId equals title.Id
                where build.Id == buildId && title.DeveloperId == developerId
                select build)
            .SingleOrDefaultAsync(ct).ConfigureAwait(false)
        ?? throw new BuildRetentionRefusedException("That build isn't one of yours.");

    private async Task RecordAsync(Build build, BuildRetentionAction action, string actor, string? reason, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        db.Add(new BuildRetentionRecord { BuildId = build.Id, Action = action, Actor = actor, Reason = reason, At = now });
        await ledger.AppendAsync(new LedgerEntry
        {
            OccurredAt = now,
            EntryType = EntryType,
            SubjectType = "build",
            SubjectId = build.Id.ToString("D"),
            PreviousState = action == BuildRetentionAction.Withdrawn ? "Available" : "Withdrawn",
            NextState = action == BuildRetentionAction.Withdrawn ? "Withdrawn" : "Available",
            Source = "developer",
            Actor = actor,
            Reason = reason is { Length: > 0 } ? reason : null,
            CorrelationId = "build-" + build.Id.ToString("N"),
        }, ct).ConfigureAwait(false);
    }
}
