using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Orders;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Orders;

/// <summary>How an operator closes a review (AGENTS.md §2, invariant 15).</summary>
public enum ReviewResolution
{
    /// <summary>Fulfil: grant, or unfreeze, the entitlements. Only for an order the rail reports paid.</summary>
    Accept = 1,

    /// <summary>Revoke every entitlement on the order. Final.</summary>
    Revoke = 2,
}

/// <summary>
/// Orders and their entitlements (AGENTS.md §4.4, §5.1; project.md §4.5). An order changes only
/// when its rail invoice does, inside the payment's own transaction (<see cref="IPaymentObserver"/>),
/// so the entitlements, fee, ledger rows and receipt of a settlement commit together or not at
/// all. The one other way in is an operator closing a review, with their identity and reason in
/// the ledger.
/// </summary>
public sealed class OrderService(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    TimeProvider time,
    ILogger<OrderService> logger) : IPaymentObserver
{
    public const string OrderSubject = "order";
    public const string EntitlementSubject = "entitlement";
    public const string FeeAccountSubject = Core.Fees.FeeEntries.Subject;
    public const string SystemActor = "system";

    /// <summary>Saves a new order and its lines (made by <see cref="Order.Create"/>), with its ledger entries.</summary>
    /// <param name="guard">
    /// Runs first, in the same transaction, for example to check and lock the developer's fee
    /// allowance before the hold is written (#112). Throwing rolls everything back.
    /// </param>
    public Task CreateAsync(Order order, IReadOnlyList<OrderLine> lines, Func<CancellationToken, Task>? guard = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(lines);
        return unitOfWork.ExecuteAsync(
            async ct =>
            {
                if (guard is not null)
                {
                    await guard(ct).ConfigureAwait(false);
                }

                db.Orders.Add(order);
                db.OrderLines.AddRange(lines);
                await AppendAsync(OrderEntry(order, "order.created", null, order.State, "checkout", null, SystemActor, null, $"order:{order.Id}:created", withAmounts: true), ct).ConfigureAwait(false);
                if (order.FeeReservation == FeeReservation.Held)
                {
                    await AppendAsync(FeeEntry(order, "fee.reserved", "checkout", null, SystemActor, null, $"fee:order:{order.Id}:reserved"), ct).ConfigureAwait(false);
                }
            },
            cancellationToken);
    }

    /// <summary>Closes an order before any payment request (payments.md §4.3).</summary>
    public Task RefuseCheckoutAsync(Guid orderId, string reason, CancellationToken cancellationToken = default) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var order = await LockAsync(orderId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"No order {orderId}.");
                var transition = OrderStateMachine.RefuseCheckout(order.Snapshot(), reason);
                order.Apply(transition, null, time.GetUtcNow());
                await AppendAsync(OrderEntry(order, "order.state", transition.Current, transition.Target, "checkout", null, SystemActor, reason, $"order:{order.Id}:state:{transition.Target}"), ct).ConfigureAwait(false);
                await ReleaseAsync(order, transition, "checkout", null, ct).ConfigureAwait(false);
            },
            cancellationToken);

    /// <inheritdoc />
    public async Task OnPaymentChangedAsync(PaymentChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!Guid.TryParseExact(change.OrderRef, "N", out var orderId) || await LockAsync(orderId, cancellationToken).ConfigureAwait(false) is not { } order)
        {
            // An invoice made for something other than an order, for example a pool top-up.
            return;
        }

        var now = time.GetUtcNow();

        // Another invoice of an order already paid by one (a dual-rail order, #96). A second
        // payment flags the order overpaid, so the developer refunds it; anything else on the
        // other invoice, such as its expiry or cancellation, doesn't move the order.
        if (order.PaidByInvoice is { } paidBy && paidBy != change.InvoiceKey)
        {
            if (change.Decision.Target.IsPaid() && !order.OverPaid)
            {
                order.MarkOverPaid(now);
                await AppendAsync(OrderEntry(order, "order.over-paid", order.State, order.State, change.Source, change.SourceEventId, SystemActor, $"second payment on {change.InvoiceKey}", $"order:{order.Id}:over-paid"), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var transition = OrderStateMachine.Decide(order.Snapshot(), change.Decision);
        var newReview = transition.NeedsReview && !(order.NeedsReview && order.ReviewReason == transition.ReviewReason);
        if (!transition.Changed && !newReview && transition.Entitlements == EntitlementAction.None && !transition.ReleaseFeeReservation
            && !(transition.OverPaid && !order.OverPaid))
        {
            return;
        }

        var previous = order.State;
        order.Apply(transition, change.InvoiceKey, now);
        if (transition.Changed)
        {
            await AppendAsync(OrderEntry(order, "order.state", previous, transition.Target, change.Source, change.SourceEventId, SystemActor, transition.ReviewReason, $"order:{order.Id}:state:{transition.Target}"), cancellationToken).ConfigureAwait(false);
        }
        else if (newReview)
        {
            await AppendAsync(OrderEntry(order, "order.review", previous, previous, change.Source, change.SourceEventId, SystemActor, transition.ReviewReason, $"order:{order.Id}:review:{transition.ReviewReason}"), cancellationToken).ConfigureAwait(false);
        }

        if (newReview)
        {
            OrderLog.SentToReview(logger, order.Id, previous, transition.Target, transition.ReviewReason!);
        }

        switch (transition.Entitlements)
        {
            case EntitlementAction.Grant:
                await GrantAsync(order, transition.Proof!, change.Source, change.SourceEventId, SystemActor, null, cancellationToken).ConfigureAwait(false);
                break;
            case EntitlementAction.Freeze:
                await FreezeAsync(order, change.Source, change.SourceEventId, transition.ReviewReason, cancellationToken).ConfigureAwait(false);
                break;
            case EntitlementAction.None:
            default:
                break;
        }

        await ReleaseAsync(order, transition, change.Source, change.SourceEventId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An operator closes an order's review. Needs the operator's identity and a reason, both kept
    /// in the ledger (AGENTS.md §4.4). Accepting needs the rail to report the order paid.
    /// </summary>
    public Task ResolveReviewAsync(Guid orderId, ReviewResolution resolution, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (operatorId == SystemActor)
        {
            throw new ArgumentException("A review is closed by a person, not by the system.", nameof(operatorId));
        }

        return unitOfWork.ExecuteAsync(
            async ct =>
            {
                var order = await LockAsync(orderId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"No order {orderId}.");
                if (!order.NeedsReview)
                {
                    throw new InvalidOperationException($"Order {orderId} isn't in review.");
                }

                var now = time.GetUtcNow();
                if (resolution == ReviewResolution.Accept)
                {
                    var transition = OrderStateMachine.OperatorAccept(order.Snapshot());
                    if (transition.Entitlements == EntitlementAction.Grant)
                    {
                        order.MarkGranted(now);
                        await GrantAsync(order, transition.Proof!, "operator", null, operatorId, reason, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (var entitlement in await EntitlementsAsync(order.Id, ct).ConfigureAwait(false))
                        {
                            if (entitlement.Unfreeze(now))
                            {
                                await AppendAsync(EntitlementEntry(order, entitlement, "entitlement.unfrozen", EntitlementStatus.Frozen, "operator", null, operatorId, reason, null), ct).ConfigureAwait(false);
                            }
                        }
                    }
                }
                else
                {
                    foreach (var entitlement in await EntitlementsAsync(order.Id, ct).ConfigureAwait(false))
                    {
                        var before = entitlement.Status;
                        if (entitlement.Revoke(now))
                        {
                            await AppendAsync(EntitlementEntry(order, entitlement, "entitlement.revoked", before, "operator", null, operatorId, reason, $"entitlement:{entitlement.Id}:revoked"), ct).ConfigureAwait(false);
                        }
                    }
                }

                order.ClearReview(now);
                var entryType = resolution == ReviewResolution.Accept ? "order.review-accepted" : "order.review-revoked";
                await AppendAsync(OrderEntry(order, entryType, order.State, order.State, "operator", null, operatorId, reason, null), ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    // project.md §4.5 step 4: entitlements, the fee, ledger rows and the receipt, in the caller's transaction.
    private async Task GrantAsync(Order order, SettlementProof proof, string source, string? sourceEventId, string actor, string? reason, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var lines = await db.OrderLines.Where(l => l.OrderId == order.Id).OrderBy(l => l.TitleId).ToListAsync(ct).ConfigureAwait(false);
        foreach (var line in lines)
        {
            var entitlement = Entitlement.Grant(order, line, proof, now);
            db.Entitlements.Add(entitlement);
            await AppendAsync(EntitlementEntry(order, entitlement, "entitlement.granted", null, source, sourceEventId, actor, reason, $"entitlement:line:{line.Id}:granted"), ct).ConfigureAwait(false);
        }

        await AppendAsync(FeeEntry(order, "fee.accrued", source, sourceEventId, actor, reason, $"fee:order:{order.Id}:accrued"), ct).ConfigureAwait(false);

        var titleIds = lines.Select(l => l.TitleId).ToList();
        var titleNames = await db.Titles.AsNoTracking().Where(t => titleIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct).ConfigureAwait(false);
        var developerName = await db.Developers.AsNoTracking().Where(d => d.Id == order.DeveloperId).Select(d => d.DisplayName).SingleAsync(ct).ConfigureAwait(false);
        var receipt = Receipt.Issue(order, lines, developerName, titleNames, now);
        db.Receipts.Add(receipt);
        await AppendAsync(OrderEntry(order, "receipt.issued", order.State, order.State, source, sourceEventId, actor, null, $"receipt:order:{order.Id}"), ct).ConfigureAwait(false);
    }

    private async Task FreezeAsync(Order order, string source, string? sourceEventId, string? reason, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var entitlement in await EntitlementsAsync(order.Id, ct).ConfigureAwait(false))
        {
            var before = entitlement.Status;
            if (entitlement.Freeze(now))
            {
                await AppendAsync(EntitlementEntry(order, entitlement, "entitlement.frozen", before, source, sourceEventId, SystemActor, reason, null), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ReleaseAsync(Order order, OrderTransition transition, string source, string? sourceEventId, CancellationToken ct)
    {
        if (transition.ReleaseFeeReservation)
        {
            await AppendAsync(FeeEntry(order, "fee.reservation-released", source, sourceEventId, SystemActor, null, $"fee:order:{order.Id}:reservation-released"), ct).ConfigureAwait(false);
        }
    }

    private async Task<List<Entitlement>> EntitlementsAsync(Guid orderId, CancellationToken ct) =>
        await db.Entitlements.Where(e => e.OrderId == orderId).OrderBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false);

    private async Task<Order?> LockAsync(Guid orderId, CancellationToken ct)
    {
        // FOR UPDATE: two changes to one order (two invoices, or an operator and a webhook) apply one after the other.
        var orders = await db.Orders.FromSql($"SELECT * FROM orders WHERE id = {orderId} FOR UPDATE").ToListAsync(ct).ConfigureAwait(false);
        return orders.SingleOrDefault();
    }

    private async Task AppendAsync(LedgerEntry entry, CancellationToken ct) =>
        await ledger.AppendAsync(entry, ct).ConfigureAwait(false);

    private LedgerEntry OrderEntry(Order order, string entryType, OrderState? previous, OrderState next, string source, string? sourceEventId, string actor, string? reason, string? idempotencyKey, bool withAmounts = false) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = entryType,
        SubjectType = OrderSubject,
        Amount = withAmounts ? order.Amount : null,
        FiatAmount = withAmounts ? order.Usd : null,
        SubjectId = order.Id.ToString("D"),
        PreviousState = previous?.ToString(),
        NextState = next.ToString(),
        Source = source,
        SourceEventId = sourceEventId,
        Actor = actor,
        Reason = reason,
        CorrelationId = order.CorrelationId,
        IdempotencyKey = idempotencyKey,
    };

    private LedgerEntry EntitlementEntry(Order order, Entitlement entitlement, string entryType, EntitlementStatus? previous, string source, string? sourceEventId, string actor, string? reason, string? idempotencyKey) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = entryType,
        SubjectType = EntitlementSubject,
        SubjectId = entitlement.Id.ToString("D"),
        PreviousState = previous?.ToString(),
        NextState = entitlement.Status.ToString(),
        Source = source,
        SourceEventId = sourceEventId,
        Actor = actor,
        Reason = reason,
        CorrelationId = order.CorrelationId,
        IdempotencyKey = idempotencyKey,
    };

    // Fee rows are kept against the developer's fee account; #109 derives the balance from them.
    private LedgerEntry FeeEntry(Order order, string entryType, string source, string? sourceEventId, string actor, string? reason, string idempotencyKey) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = entryType,
        SubjectType = FeeAccountSubject,
        SubjectId = order.DeveloperId.ToString("D"),
        FiatAmount = order.Fee,
        Source = source,
        SourceEventId = sourceEventId,
        Actor = actor,
        Reason = reason ?? $"order {order.Id}",
        CorrelationId = order.CorrelationId,
        IdempotencyKey = idempotencyKey,
    };
}

internal static partial class OrderLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Order {OrderId} ({Current} → {Target}) sent to manual review: {Reason}.")]
    public static partial void SentToReview(ILogger logger, Guid orderId, OrderState current, OrderState target, string reason);
}
