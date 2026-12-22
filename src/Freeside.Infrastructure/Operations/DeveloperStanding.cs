using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Freeside.Core.Persistence;
using Freeside.Core.Refunds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Operations;

/// <summary>
/// Ongoing monitoring (#81; project.md §5 "Ongoing", §4.7). Once a day it measures each developer
/// against three thresholds and opens a review item for each one crossed:
/// <list type="bullet">
/// <item><see cref="RefundRate"/>: more than <see cref="RefundRateBps"/> of their paid orders in
/// <see cref="Window"/> drew a refund request, once there are at least <see cref="MinOrders"/>.</item>
/// <item><see cref="DmcaVolume"/>: <see cref="DmcaNoticesForReview"/> or more notices received in
/// <see cref="Window"/>, whatever their outcome so far.</item>
/// <item><see cref="RefundSlaMisses"/>: <see cref="StrikesForReview"/> refund strikes in a year, one
/// before <see cref="Refunds.RefundSla"/> pauses sales at three.</item>
/// </list>
/// A review item only asks an operator to look. It never pauses sales: the pauses are the refund
/// SLA's (three strikes) and the repeat-infringer rule's (three upheld notices), and like every
/// pause they stop new sales only (P3). Closing an item gives a clean slate: only events after it
/// count toward the next one.
/// </summary>
public sealed partial class DeveloperStanding(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    TimeProvider time,
    ILogger<DeveloperStanding> logger)
{
    public const string SubjectType = "developer-standing";
    public const string Flagged = "standing.flagged";
    public const string Cleared = "standing.cleared";

    public const string RefundRate = "refund-rate";
    public const string DmcaVolume = "dmca-notices";
    public const string RefundSlaMisses = "refund-sla";

    public const int RefundRateBps = 2_000;
    public const int MinOrders = 10;
    public const int DmcaNoticesForReview = 2;
    public const int StrikesForReview = 2;

    public static readonly TimeSpan Window = TimeSpan.FromDays(90);

    /// <summary>A developer's numbers over the window, after the last cleared review of each kind.</summary>
    public sealed record Measures(int PaidOrders, int RefundRequests, int Notices, int Strikes)
    {
        /// <summary>Refund requests per paid order, in basis points; 0 with no orders.</summary>
        public int RefundRateBps => PaidOrders == 0 ? 0 : (int)(10_000L * RefundRequests / PaidOrders);
    }

    /// <summary>Which thresholds <paramref name="m"/> crosses, with the reason recorded for each.</summary>
    public static IReadOnlyList<(string Code, string Reason)> Crossed(Measures m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var crossed = new List<(string, string)>();
        if (m.PaidOrders >= MinOrders && m.RefundRateBps > RefundRateBps)
        {
            crossed.Add((RefundRate, $"{m.RefundRequests} refund requests on {m.PaidOrders} paid orders in {Window.Days} days ({m.RefundRateBps / 100}%)"));
        }

        if (m.Notices >= DmcaNoticesForReview)
        {
            crossed.Add((DmcaVolume, $"{m.Notices} DMCA notices received in {Window.Days} days"));
        }

        if (m.Strikes >= StrikesForReview)
        {
            crossed.Add((RefundSlaMisses, $"{m.Strikes} refunds not sent within the SLA in the last year; sales pause at {Refunds.RefundSla.StrikesToPause}"));
        }

        return crossed;
    }

    /// <summary>One pass over every developer. Returns how many review items it opened.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var opened = 0;
        foreach (var developerId in await db.Developers.AsNoTracking().Select(d => d.Id).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await StateAsync(developerId, cancellationToken).ConfigureAwait(false);
            foreach (var (code, reason) in Crossed(await MeasureAsync(developerId, state, now, cancellationToken).ConfigureAwait(false)))
            {
                if (state.TryGetValue(code, out var last) && last.Open)
                {
                    continue;
                }

                await unitOfWork.ExecuteAsync(ct => ledger.AppendAsync(Entry(developerId, Flagged, code, "system", reason, now), ct), cancellationToken).ConfigureAwait(false);
                LogFlagged(developerId, code, reason);
                opened++;
            }
        }

        return opened;
    }

    /// <summary>An operator closes an item, with their identity and reason on the ledger.</summary>
    public async Task ClearAsync(Guid developerId, string code, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var state = await StateAsync(developerId, cancellationToken).ConfigureAwait(false);
        if (!state.TryGetValue(code, out var last) || !last.Open)
        {
            return;
        }

        await unitOfWork.ExecuteAsync(ct => ledger.AppendAsync(Entry(developerId, Cleared, code, operatorId, reason, time.GetUtcNow()), ct), cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Measures> MeasureAsync(Guid developerId, IReadOnlyDictionary<string, (bool Open, DateTimeOffset At)> state, DateTimeOffset now, CancellationToken cancellationToken)
    {
        DateTimeOffset Since(string code, TimeSpan window) =>
            state.TryGetValue(code, out var last) && !last.Open && last.At > now - window ? last.At : now - window;

        var refundsSince = Since(RefundRate, Window);
        var paid = await db.Orders.AsNoTracking()
            .CountAsync(o => o.DeveloperId == developerId && (o.State == OrderState.Paid || o.State == OrderState.PaidLate) && o.CreatedAt >= refundsSince, cancellationToken)
            .ConfigureAwait(false);
        var refunds = await db.RefundRequests.AsNoTracking()
            .CountAsync(r => r.DeveloperId == developerId && r.RequestedAt >= refundsSince, cancellationToken).ConfigureAwait(false);

        var dmcaSince = Since(DmcaVolume, Window);
        var notices = await db.Set<Dmca.DmcaNotice>().AsNoTracking()
            .CountAsync(n => n.DeveloperId == developerId && n.ReceivedAt >= dmcaSince, cancellationToken).ConfigureAwait(false);

        var strikesSince = Since(RefundSlaMisses, Refunds.RefundSla.StrikeWindow);
        var strikes = await db.RefundRequests.AsNoTracking()
            .CountAsync(r => r.DeveloperId == developerId && r.StruckAt != null && r.StruckAt >= strikesSince, cancellationToken).ConfigureAwait(false);
        return new Measures(paid, refunds, notices, strikes);
    }

    // The latest flag or clear per threshold decides whether its item is open.
    private async Task<Dictionary<string, (bool Open, DateTimeOffset At)>> StateAsync(Guid developerId, CancellationToken cancellationToken)
    {
        var subject = developerId.ToString("D");
        var rows = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && (e.EntryType == Flagged || e.EntryType == Cleared))
            .OrderBy(e => e.Id)
            .Select(e => new { e.EntryType, e.NextState, e.OccurredAt })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.GroupBy(r => r.NextState ?? "").ToDictionary(g => g.Key, g => (g.Last().EntryType == Flagged, g.Last().OccurredAt), StringComparer.Ordinal);
    }

    private static LedgerEntry Entry(Guid developerId, string type, string code, string actor, string reason, DateTimeOffset at) => new()
    {
        OccurredAt = at,
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = developerId.ToString("D"),
        NextState = code,
        Source = "standing",
        Actor = actor,
        Reason = reason.Length <= LedgerEntry.MaxReasonLength ? reason : reason[..LedgerEntry.MaxReasonLength],
        CorrelationId = $"standing-{developerId:N}",
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Developer {DeveloperId} crossed the {Code} threshold: {Reason}. Review item opened.")]
    private partial void LogFlagged(Guid developerId, string code, string reason);
}

/// <summary>Runs <see cref="DeveloperStanding"/> daily in the worker.</summary>
internal sealed partial class DeveloperStandingService(IServiceScopeFactory scopes, TimeProvider time, ILogger<DeveloperStandingService> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DeveloperStanding>().RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(Every, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The developer standing pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
