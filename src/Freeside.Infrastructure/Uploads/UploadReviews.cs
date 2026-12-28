using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Core.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Uploads;

/// <summary>
/// Review of a developer's uploads after repeated violations (#105; project.md §5): once
/// <see cref="UploadOptions.ViolationsForReview"/> uploads (builds or title media) are rejected for breaking the rules
/// within <see cref="UploadOptions.ViolationWindow"/>, new uploads are refused until an operator
/// closes the review. Opening and closing are ledger rows. Published builds and buyers'
/// libraries are untouched (P3).
/// </summary>
public sealed partial class UploadReviews(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOptionsMonitor<UploadOptions> options,
    TimeProvider time,
    ILogger<UploadReviews> logger)
{
    public const string SubjectType = "developer-uploads";
    public const string Opened = "upload-review.opened";
    public const string Closed = "upload-review.closed";

    public async Task<bool> IsOpenAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var subject = developerId.ToString("D");
        var last = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && (e.EntryType == Opened || e.EntryType == Closed))
            .OrderByDescending(e => e.Id)
            .Select(e => e.EntryType)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return last == Opened;
    }

    /// <summary>Opens a review if the developer has reached the threshold. Returns true if one is open afterwards.</summary>
    public async Task<bool> ConsiderAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        if (await IsOpenAsync(developerId, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        var settings = options.CurrentValue;
        var since = time.GetUtcNow() - settings.ViolationWindow;
        var subject = developerId.ToString("D");

        // Count only violations after the last review closed, so closing one gives a clean slate.
        var closedAt = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && e.EntryType == Closed)
            .MaxAsync(e => (DateTimeOffset?)e.OccurredAt, cancellationToken).ConfigureAwait(false);
        if (closedAt > since)
        {
            since = closedAt.Value;
        }

        var violations = await db.BuildUploads.AsNoTracking()
            .CountAsync(u => u.DeveloperId == developerId && u.Violation && u.UpdatedAt > since, cancellationToken).ConfigureAwait(false);

        // Title media (#205) count too: the same developer, the same quarantine.
        violations += await db.TitleMedia.AsNoTracking()
            .CountAsync(m => m.DeveloperId == developerId && m.Violation && m.UpdatedAt > since, cancellationToken).ConfigureAwait(false);
        if (violations < settings.ViolationsForReview)
        {
            return false;
        }

        await unitOfWork.ExecuteAsync(
            ct => ledger.AppendAsync(Entry(developerId, Opened, "system", $"{violations} rejected uploads since {since:u}"), ct),
            cancellationToken).ConfigureAwait(false);
        LogOpened(logger, developerId, violations);
        return true;
    }

    /// <summary>Opens a review at once, for example on a malware hit (#106). Does nothing if one is open.</summary>
    public async Task OpenAsync(Guid developerId, string reason, CancellationToken cancellationToken = default)
    {
        if (await IsOpenAsync(developerId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await unitOfWork.ExecuteAsync(ct => ledger.AppendAsync(Entry(developerId, Opened, "system", reason), ct), cancellationToken).ConfigureAwait(false);
        LogOpened(logger, developerId, 1);
    }

    /// <summary>An operator closes the review, with their identity and reason on the ledger.</summary>
    public async Task CloseAsync(Guid developerId, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (!await IsOpenAsync(developerId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await unitOfWork.ExecuteAsync(ct => ledger.AppendAsync(Entry(developerId, Closed, operatorId, reason), ct), cancellationToken).ConfigureAwait(false);
    }

    private LedgerEntry Entry(Guid developerId, string type, string actor, string reason) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = developerId.ToString("D"),
        NextState = type == Opened ? "review" : "open",
        Source = "uploads",
        Actor = actor,
        Reason = reason.Length <= LedgerEntry.MaxReasonLength ? reason : reason[..LedgerEntry.MaxReasonLength],
        CorrelationId = $"upload-review-{developerId:N}",
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Developer {DeveloperId}'s uploads went to review after {Violations} rejections.")]
    private static partial void LogOpened(ILogger logger, Guid developerId, int violations);
}
