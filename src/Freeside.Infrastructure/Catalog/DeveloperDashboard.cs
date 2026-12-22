using Freeside.Core.Fees;
using Freeside.Core.Orders;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Fees;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Catalog;

/// <summary>A dashboard period.</summary>
public enum SalesPeriod
{
    Last30Days = 30,
    Last90Days = 90,
    Last365Days = 365,
    AllTime = 0,
}

/// <summary>One title's sales in a period. Amounts are what buyers paid: USD at each order's locked rate, and msat.</summary>
public sealed record TitleSales(Guid TitleId, string TitleName, int Sales, long UsdMinor, long AmountMsat, int Refunds, long RefundedUsdMinor, long RefundedMsat)
{
    public long NetUsdMinor => UsdMinor - RefundedUsdMinor;

    public long NetMsat => AmountMsat - RefundedMsat;
}

/// <summary>The fee account at a glance.</summary>
public sealed record FeeSummary(FeeAccount Account, DateOnly? NextDebitOn, long? NextDebitMinor);

/// <summary>An order as the developer may see it: no buyer name, email, npub or ZIP (AGENTS.md invariant 10).</summary>
public sealed record DeveloperOrderView(
    Guid OrderId,
    string TitleName,
    OrderState State,
    bool NeedsReview,
    long UsdMinor,
    long AmountMsat,
    long FeeMinor,
    string BuyerUsState,
    bool GuestBuyer,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PaidAt,
    RefundStatus? Refund);

/// <summary>
/// The developer dashboard (#74; project.md §3.1). Sales come from the ledger: an order counts as a
/// sale from its first <c>order.state</c> row into Paid or PaidLate, and a refund from its
/// <c>refund.completed</c> row. Nothing is a stored counter. Amounts are the order lines', which
/// are locked when the order is created and equal the <c>order.created</c> row.
/// </summary>
public sealed class DeveloperDashboard(FreesideDbContext db, FeeAccounts fees, TimeProvider time)
{
    // Earlier than any order; keeps the query's parameter an ordinary timestamp.
    private static readonly DateTimeOffset _beforeLaunch = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed record SaleRow(Guid TitleId, string TitleName, long UsdMinor, long AmountMsat, bool Refunded, long RefundUsdMinor, long RefundMsat);

    public async Task<IReadOnlyList<TitleSales>> SalesAsync(Guid developerId, SalesPeriod period, CancellationToken cancellationToken = default)
    {
        var since = period == SalesPeriod.AllTime ? _beforeLaunch : time.GetUtcNow().AddDays(-(int)period);

        // Sales: paid in the period. Refunds: completed in the period, whenever the sale was.
        var rows = await db.Database.SqlQuery<SaleRow>($"""
            WITH paid AS (
                SELECT l.subject_id, min(l.occurred_at) AS paid_at
                FROM ledger_entries l
                JOIN orders o ON o.id::text = l.subject_id
                WHERE l.subject_type = 'order' AND l.entry_type = 'order.state' AND l.next_state IN ('Paid', 'PaidLate')
                  AND o.developer_id = {developerId}
                GROUP BY l.subject_id
            ),
            refunded AS (
                SELECT r.order_line_id, r.usd_minor, r.amount_msat, l.occurred_at AS refunded_at
                FROM ledger_entries l
                JOIN (SELECT rr.id, e.order_line_id, rr.usd_minor, rr.amount_msat FROM refund_requests rr JOIN entitlements e ON e.id = rr.entitlement_id WHERE rr.developer_id = {developerId}) r
                  ON r.id::text = l.subject_id
                WHERE l.subject_type = 'refund' AND l.entry_type = 'refund.completed'
            )
            SELECT ol.title_id AS title_id, t.name AS title_name,
                   CASE WHEN p.paid_at >= {since} THEN ol.usd_minor ELSE 0 END AS usd_minor,
                   CASE WHEN p.paid_at >= {since} THEN ol.amount_msat ELSE 0 END AS amount_msat,
                   (rf.refunded_at IS NOT NULL AND rf.refunded_at >= {since}) AS refunded,
                   CASE WHEN rf.refunded_at >= {since} THEN rf.usd_minor ELSE 0 END AS refund_usd_minor,
                   CASE WHEN rf.refunded_at >= {since} THEN rf.amount_msat ELSE 0 END AS refund_msat
            FROM paid p
            JOIN order_lines ol ON ol.order_id::text = p.subject_id
            JOIN titles t ON t.id = ol.title_id
            LEFT JOIN refunded rf ON rf.order_line_id = ol.id
            WHERE p.paid_at >= {since} OR rf.refunded_at >= {since}
            """).ToListAsync(cancellationToken).ConfigureAwait(false);

        return [.. rows
            .GroupBy(r => (r.TitleId, r.TitleName))
            .Select(g => new TitleSales(
                g.Key.TitleId,
                g.Key.TitleName,
                g.Count(r => r.UsdMinor > 0 || r.AmountMsat > 0),
                g.Sum(r => r.UsdMinor),
                g.Sum(r => r.AmountMsat),
                g.Count(r => r.Refunded),
                g.Sum(r => r.RefundUsdMinor),
                g.Sum(r => r.RefundMsat)))
            .OrderByDescending(s => s.UsdMinor).ThenBy(s => s.TitleName, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>One of the developer's orders by ID, or null if it isn't theirs.</summary>
    public async Task<DeveloperOrderView?> OrderAsync(Guid developerId, Guid orderId, CancellationToken cancellationToken = default)
    {
        var row = await (
                from order in db.Orders.AsNoTracking()
                where order.Id == orderId && order.DeveloperId == developerId
                join line in db.OrderLines.AsNoTracking() on order.Id equals line.OrderId
                join title in db.Titles.AsNoTracking() on line.TitleId equals title.Id
                select new { order, title.Name })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var subject = orderId.ToString("D");
        var paidAt = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == "order" && e.SubjectId == subject && e.EntryType == "order.state" && (e.NextState == "Paid" || e.NextState == "PaidLate"))
            .OrderBy(e => e.Id).Select(e => (DateTimeOffset?)e.OccurredAt).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var refund = await db.RefundRequests.AsNoTracking()
            .Where(r => r.OrderId == orderId).OrderByDescending(r => r.RequestedAt).Select(r => (RefundStatus?)r.Status)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var o = row.order;
        return new DeveloperOrderView(o.Id, row.Name, o.State, o.NeedsReview, o.UsdMinor, o.AmountMsat, o.FeeMinor,
            o.BuyerUsState, o.HolderKind == HolderKind.ClaimToken, o.CreatedAt, paidAt, refund);
    }

    public async Task<FeeSummary> FeesAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var account = await fees.GetAsync(developerId, cancellationToken).ConfigureAwait(false);
        var next = await db.FeeDebits.AsNoTracking()
            .Where(d => d.DeveloperId == developerId && d.State == FeeDebitState.Announced)
            .OrderBy(d => d.DebitOn).Select(d => new { d.DebitOn, d.AmountMinor })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new FeeSummary(account, next?.DebitOn, next?.AmountMinor);
    }
}
