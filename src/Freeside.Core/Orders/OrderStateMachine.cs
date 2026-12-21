using Freeside.Core.Payments;

namespace Freeside.Core.Orders;

/// <summary>What happens to an order's entitlements on a transition.</summary>
public enum EntitlementAction
{
    None = 0,

    /// <summary>Grant one active entitlement per line (AGENTS.md §2, invariant 3).</summary>
    Grant = 1,

    /// <summary>Freeze the granted entitlements for review (AGENTS.md §4.4: backward transitions).</summary>
    Freeze = 2,
}

/// <summary>
/// Proof, for <see cref="Entitlement"/>, that a grant came from <see cref="OrderStateMachine"/>
/// acting on a server-verified, re-fetched rail invoice, never from a client signal (AGENTS.md §2,
/// invariant 2). Only this assembly can make one.
/// </summary>
public sealed class SettlementProof
{
    internal SettlementProof(Guid orderId, OrderState state)
    {
        OrderId = orderId;
        State = state;
    }

    public Guid OrderId { get; }

    public OrderState State { get; }
}

/// <summary>The outcome of applying a payment decision to an order.</summary>
public sealed record OrderTransition(
    OrderState Current,
    OrderState Target,
    bool OverPaid,
    string? ReviewReason,
    EntitlementAction Entitlements,
    bool ReleaseFeeReservation)
{
    public bool Changed => Target != Current;

    public bool NeedsReview => ReviewReason is not null;

    /// <summary>Set only when <see cref="Entitlements"/> is <see cref="EntitlementAction.Grant"/>.</summary>
    public SettlementProof? Proof { get; init; }
}

/// <summary>Where an order stands before a payment decision is applied.</summary>
public sealed record OrderSnapshot(Guid OrderId, OrderState State, bool NeedsReview, bool EntitlementsGranted, FeeReservation FeeReservation);

/// <summary>
/// Applies a <see cref="PaymentDecision"/> (already mapped from the re-fetched rail invoice by
/// <see cref="PaymentStateMachine"/>) to an order. A pure function that never throws.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Entitlements are granted once, only on a paid target with no review reason, and only if
/// the order was never sent to review: once frozen, only an operator decides (invariant 15).</item>
/// <item>Any review reason, or any move away from paid, freezes granted entitlements.</item>
/// <item>An order that closes without payment releases its fee reservation.</item>
/// </list>
/// </remarks>
public static class OrderStateMachine
{
    public const OrderState Initial = OrderState.AwaitingPayment;

    public static OrderTransition Decide(OrderSnapshot order, PaymentDecision payment)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(payment);

        if (!Enum.IsDefined(order.State) || !Enum.IsDefined(payment.Target))
        {
            return new OrderTransition(order.State, order.State, payment.OverPaid, ReviewReasons.Unmapped, Freeze(order), false);
        }

        var target = OrderStates.FromPayment(payment.Target);
        var reason = payment.ReviewReason;

        // An order closed before any payment request was made has nothing to follow.
        if (order.State == OrderState.CheckoutRefused)
        {
            return new OrderTransition(order.State, order.State, payment.OverPaid, reason ?? ReviewReasons.UnexpectedTransition, Freeze(order), false);
        }

        // Moving off paid once entitlements exist is always reviewed, whatever the rail says.
        if (order.EntitlementsGranted && !target.IsPaid() && reason is null)
        {
            reason = ReviewReasons.UnexpectedTransition;
        }

        var action = EntitlementAction.None;
        SettlementProof? proof = null;
        if (reason is not null)
        {
            action = Freeze(order);
        }
        else if (target.IsPaid() && !order.EntitlementsGranted && !order.NeedsReview)
        {
            action = EntitlementAction.Grant;
            proof = new SettlementProof(order.OrderId, target);
        }

        var release = order.FeeReservation == FeeReservation.Held && !order.EntitlementsGranted && target.IsClosedUnpaid();
        return new OrderTransition(order.State, target, payment.OverPaid, reason, action, release) { Proof = proof };
    }

    /// <summary>Closes an order before any payment request (payments.md §4.3: a failed payout-config check).</summary>
    public static OrderTransition RefuseCheckout(OrderSnapshot order, string reason)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (order.State != OrderState.AwaitingPayment || order.EntitlementsGranted)
        {
            throw new InvalidOperationException($"Order {order.OrderId} is {order.State}; only an order awaiting payment can be refused.");
        }

        return new OrderTransition(order.State, OrderState.CheckoutRefused, false, null, EntitlementAction.None, order.FeeReservation == FeeReservation.Held);
    }

    /// <summary>
    /// An operator clears a review and lets the order be fulfilled. Only allowed when the rail
    /// itself reports the order paid: an operator can't turn an unpaid order into a paid one
    /// (AGENTS.md §2, invariant 2). A manual mark in the rail's own UI arrives as a paid state in
    /// review, and this is how it is then accepted (§4.4: manuallyMarked).
    /// </summary>
    public static OrderTransition OperatorAccept(OrderSnapshot order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (!order.State.IsPaid())
        {
            throw new InvalidOperationException($"Order {order.OrderId} is {order.State}; only an order the rail reports paid can be accepted.");
        }

        var action = order.EntitlementsGranted ? EntitlementAction.None : EntitlementAction.Grant;
        return new OrderTransition(order.State, order.State, false, null, action, false)
        {
            Proof = action == EntitlementAction.Grant ? new SettlementProof(order.OrderId, order.State) : null,
        };
    }

    private static EntitlementAction Freeze(OrderSnapshot order) => order.EntitlementsGranted ? EntitlementAction.Freeze : EntitlementAction.None;
}
