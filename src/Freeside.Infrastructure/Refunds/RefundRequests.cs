using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Freeside.Core.Persistence;
using Freeside.Core.Refunds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Freeside.Infrastructure.Refunds;

/// <summary>What a buyer sees before asking for a refund of one purchase.</summary>
/// <param name="Refusal">Why a refund can't be requested, or null when it can.</param>
public sealed record RefundOffer(
    Guid EntitlementId,
    string TitleName,
    string DeveloperName,
    long AmountMsat,
    long UsdMinor,
    DateTimeOffset PurchasedAt,
    DateTimeOffset WindowEnds,
    RefundEligibility? Eligibility,
    RefundRequest? Existing,
    string? Refusal);

/// <summary>
/// Buyer refund requests (#117; project.md §4.7, D3). A request is allowed within 30 days of
/// purchase, even after download and play, or within the developer's longer window. A buyer past
/// the abuse thresholds can still ask, but it's the developer's call. The buyer names the
/// destination; the platform records it for the developer and never sends money (P1, P2).
/// </summary>
public sealed class RefundRequests(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, IOptions<BitcoinOptions> bitcoin, TimeProvider time)
{
    public async Task<RefundOffer?> OfferAsync(IReadOnlyCollection<EntitlementHolder> holders, Guid entitlementId, CancellationToken cancellationToken = default)
    {
        var found = await FindAsync(holders, entitlementId, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return null;
        }

        var (entitlement, order, line, title, developer) = found.Value;
        var now = time.GetUtcNow();
        var purchased = entitlement.CreatedAt;
        var windowEnds = purchased.AddDays(Math.Max(RefundPolicy.FloorDays, developer.RefundWindowDays));
        var existing = await db.RefundRequests.AsNoTracking()
            .Where(r => r.EntitlementId == entitlement.Id && r.Status != RefundStatus.Declined)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        string? refusal = null;
        RefundEligibility? eligibility = null;
        if (existing is not null)
        {
            refusal = existing.Status == RefundStatus.Completed ? "This purchase was refunded." : "You've already asked for a refund of this purchase.";
        }
        else if (entitlement.Status != EntitlementStatus.Active)
        {
            refusal = "This purchase is under review, so it can't be refunded right now.";
        }
        else if (now > windowEnds)
        {
            refusal = $"The refund window for this purchase ended on {windowEnds:yyyy-MM-dd}.";
        }
        else
        {
            eligibility = await EligibilityAsync(entitlement, purchased, now, cancellationToken).ConfigureAwait(false);
        }

        return new RefundOffer(entitlement.Id, title.Name, developer.DisplayName, line.AmountMsat, line.UsdMinor, purchased, windowEnds, eligibility, existing, refusal);
    }

    /// <exception cref="RefundRefusedException">The request isn't allowed, or the destination isn't usable.</exception>
    public async Task<RefundRequest> RequestAsync(IReadOnlyCollection<EntitlementHolder> holders, Guid entitlementId, string? destination, string? note, CancellationToken cancellationToken = default)
    {
        var offer = await OfferAsync(holders, entitlementId, cancellationToken).ConfigureAwait(false)
            ?? throw new RefundRefusedException("That purchase isn't in your library.");
        if (offer.Refusal is { } refusal || offer.Eligibility is not { } eligibility)
        {
            throw new RefundRefusedException(offer.Refusal ?? "This purchase can't be refunded.");
        }

        var now = time.GetUtcNow();
        var (kind, normalized) = RefundDestinations.Parse(destination, bitcoin.Value.GetNetwork(), offer.AmountMsat, now);
        if (note is { Length: > RefundRequest.MaxNoteLength })
        {
            throw new RefundRefusedException($"Keep the note under {RefundRequest.MaxNoteLength} characters.");
        }

        RefundRequest? request = null;
        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    var (entitlement, order, line, _, _) = (await FindAsync(holders, entitlementId, ct).ConfigureAwait(false))!.Value;
                    request = RefundRequest.Open(order, line, entitlement, eligibility, kind, normalized, string.IsNullOrWhiteSpace(note) ? null : note, now);
                    db.RefundRequests.Add(request);
                    await ledger.AppendAsync(new LedgerEntry
                    {
                        OccurredAt = now,
                        EntryType = "refund.requested",
                        SubjectType = "refund",
                        SubjectId = request.Id.ToString("D"),
                        NextState = $"{RefundStatus.Requested}/{eligibility}",
                        Amount = new Core.Monetary.MilliSats(request.AmountMsat),
                        FiatAmount = new Core.Monetary.Money(request.UsdMinor, Core.Monetary.Currency.Usd),
                        Source = "buyer",
                        Actor = "buyer",
                        Reason = $"order {order.Id:D}; destination {kind}",
                        IdempotencyKey = $"refund:{request.Id:N}:requested",
                        CorrelationId = order.CorrelationId,
                    }, ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new RefundRefusedException("You've already asked for a refund of this purchase.", ex);
        }

        return request!;
    }

    /// <summary>The developer's refund queue: open requests first, oldest due first, then recent closed ones.</summary>
    public async Task<IReadOnlyList<(RefundRequest Request, string TitleName)>> QueueAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var rows = await (
                from request in db.RefundRequests.AsNoTracking()
                join developer in db.Developers.AsNoTracking() on request.DeveloperId equals developer.Id
                join title in db.Titles.AsNoTracking() on request.TitleId equals title.Id
                where developer.AccountId == accountId
                orderby request.Status == RefundStatus.Completed || request.Status == RefundStatus.Declined, request.DueAt
                select new { request, title.Name })
            .Take(200)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => (r.request, r.Name))];
    }

    // Abuse controls (§4.7): this holder's refunds and purchases in the last 90 days.
    private async Task<RefundEligibility> EligibilityAsync(Entitlement entitlement, DateTimeOffset purchased, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now.AddDays(-RefundPolicy.AbuseWindowDays);
        var refunds = await db.RefundRequests.AsNoTracking()
            .CountAsync(r => r.HolderKind == entitlement.HolderKind && r.HolderId == entitlement.HolderId && r.RequestedAt >= since && r.Status != RefundStatus.Declined, cancellationToken)
            .ConfigureAwait(false);
        var purchases = await db.Entitlements.AsNoTracking()
            .CountAsync(e => e.HolderKind == entitlement.HolderKind && e.HolderId == entitlement.HolderId && e.OrderId != null && e.CreatedAt >= since, cancellationToken)
            .ConfigureAwait(false);
        if (!RefundPolicy.InGoodStanding(refunds, purchases))
        {
            return RefundEligibility.Discretionary;
        }

        return now <= purchased.AddDays(RefundPolicy.FloorDays) ? RefundEligibility.Floor : RefundEligibility.DeveloperWindow;
    }

    private async Task<(Entitlement Entitlement, Order Order, OrderLine Line, Title Title, Developer Developer)?> FindAsync(IReadOnlyCollection<EntitlementHolder> holders, Guid entitlementId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(holders);
        var accounts = holders.Where(h => h.Kind == HolderKind.Account).Select(h => h.Id).ToList();
        var tokens = holders.Where(h => h.Kind == HolderKind.ClaimToken).Select(h => h.Id).ToList();
        var row = await (
                from entitlement in db.Entitlements
                where entitlement.Id == entitlementId && entitlement.OrderId != null
                    && ((entitlement.HolderKind == HolderKind.Account && accounts.Contains(entitlement.HolderId))
                        || (entitlement.HolderKind == HolderKind.ClaimToken && tokens.Contains(entitlement.HolderId)))
                join order in db.Orders on entitlement.OrderId equals order.Id
                join line in db.OrderLines on entitlement.OrderLineId equals line.Id
                join title in db.Titles.AsNoTracking() on entitlement.TitleId equals title.Id
                join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                select new { entitlement, order, line, title, developer })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null || !row.order.State.IsPaid() ? null : (row.entitlement, row.order, row.line, row.title, row.developer);
    }
}
