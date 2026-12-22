using System.Text.Json;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Fees;

/// <summary>
/// Why a developer's new sales are paused (project.md §4.4). These are the only reasons (P7, P8):
/// a low or empty pool with a valid mandate, or anything wrong on the platform's side, is never one.
/// </summary>
public static class PauseReasons
{
    /// <summary>An insufficient-funds return (R01/R09) not fixed within 7 days.</summary>
    public const string ReturnNotFixed = "ach-return-not-fixed";

    /// <summary>An unauthorized-debit return (R10/R11/R29): immediate, and sent to review.</summary>
    public const string UnauthorizedReturn = "ach-unauthorized-return";

    /// <summary>A developer without a mandate past the grace allowance (#112).</summary>
    public const string GraceExceeded = "grace-allowance-exceeded";

    /// <summary>Three refund SLA strikes (project.md §4.7, #119). An operator reviews and ends it.</summary>
    public const string RefundStrikes = "refund-strikes";

    /// <summary>Repeated DMCA notices that hold (#128; 17 U.S.C. § 512(i)). An operator reviews and ends it.</summary>
    public const string RepeatInfringer = "repeat-infringer";

    public static readonly IReadOnlyList<string> All = [ReturnNotFixed, UnauthorizedReturn, GraceExceeded, RefundStrikes, RepeatInfringer];
}

/// <summary>
/// Pauses and resumes a developer's new sales (#112, #113). Each reason starts and ends on its
/// own, as ledger rows; the developer is paused while any reason is open and resumes when the
/// last one ends. Pauses stop new sales only: libraries and downloads are untouched (P3).
/// </summary>
public sealed partial class SalesPauses(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOutbox outbox,
    TimeProvider time,
    ILogger<SalesPauses> logger)
{
    public const string SubjectType = "developer-sales";
    public const string Started = "sales.pause-started";
    public const string Ended = "sales.pause-ended";
    public const string PausedMessageType = "developer.sales-paused";

    /// <summary>The reasons open now, from the ledger.</summary>
    public async Task<IReadOnlySet<string>> OpenAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var subject = developerId.ToString("D");
        var rows = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && (e.EntryType == Started || e.EntryType == Ended))
            .OrderBy(e => e.Id)
            .Select(e => new { e.EntryType, e.NextState })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.EntryType == Started)
            {
                open.Add(row.NextState!);
            }
            else
            {
                open.Remove(row.NextState!);
            }
        }

        return open;
    }

    /// <summary>Opens <paramref name="reason"/>. Returns false if it was already open.</summary>
    public async Task<bool> StartAsync(Guid developerId, string reason, string detail, string actor, string correlationId, CancellationToken cancellationToken = default)
    {
        var started = false;
        await unitOfWork.ExecuteAsync(
            async ct => started = await StartWithinAsync(developerId, reason, detail, actor, correlationId, ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return started;
    }

    /// <summary>As <see cref="StartAsync"/>, inside the caller's unit of work.</summary>
    public async Task<bool> StartWithinAsync(Guid developerId, string reason, string detail, string actor, string correlationId, CancellationToken cancellationToken = default)
    {
        RequireReason(reason);
        if ((await OpenAsync(developerId, cancellationToken).ConfigureAwait(false)).Contains(reason))
        {
            return false;
        }

        var developer = await db.Developers.SingleAsync(d => d.Id == developerId, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await ledger.AppendAsync(Entry(developerId, Started, reason, detail, actor, correlationId, now), cancellationToken).ConfigureAwait(false);
        if (developer.Status == DeveloperStatus.Active)
        {
            developer.Pause(now);
        }

        outbox.Add(PausedMessageType, JsonSerializer.Serialize(new SalesPaused(developerId, reason, detail, now)), correlationId);
        LogPaused(logger, developerId, reason, detail);
        return true;
    }

    /// <summary>Closes <paramref name="reason"/>, and resumes sales if nothing else is open. Returns false if it wasn't open.</summary>
    public async Task<bool> EndAsync(Guid developerId, string reason, string detail, string actor, string correlationId, CancellationToken cancellationToken = default)
    {
        RequireReason(reason);
        var open = await OpenAsync(developerId, cancellationToken).ConfigureAwait(false);
        if (!open.Contains(reason))
        {
            return false;
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var developer = await db.Developers.SingleAsync(d => d.Id == developerId, ct).ConfigureAwait(false);
                var now = time.GetUtcNow();
                await ledger.AppendAsync(Entry(developerId, Ended, reason, detail, actor, correlationId, now), ct).ConfigureAwait(false);
                if (open.Count == 1 && developer.Status == DeveloperStatus.Paused)
                {
                    developer.Resume(now);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static void RequireReason(string reason)
    {
        if (!PauseReasons.All.Contains(reason))
        {
            throw new ArgumentException($"'{reason}' isn't a pause reason (project.md §4.4 lists them).", nameof(reason));
        }
    }

    private static LedgerEntry Entry(Guid developerId, string type, string reason, string detail, string actor, string correlationId, DateTimeOffset now) => new()
    {
        OccurredAt = now,
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = developerId.ToString("D"),
        NextState = reason,
        Source = "fees",
        Actor = actor,
        Reason = detail.Length <= LedgerEntry.MaxReasonLength ? detail : detail[..LedgerEntry.MaxReasonLength],
        CorrelationId = correlationId,
    };

    public sealed record SalesPaused(Guid DeveloperId, string Reason, string Detail, DateTimeOffset At);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Developer {DeveloperId}'s new sales are paused: {Reason} ({Detail}).")]
    private static partial void LogPaused(ILogger logger, Guid developerId, string reason, string detail);
}
