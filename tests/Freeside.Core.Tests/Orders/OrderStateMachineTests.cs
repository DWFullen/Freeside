using Freeside.Core.Orders;
using Freeside.Core.Payments;
using FsCheck;
using FsCheck.Xunit;
using P = Freeside.Core.Payments.PaymentState;

namespace Freeside.Core.Tests.Orders;

/// <summary>
/// AGENTS.md §4.4 and §2 invariants 2, 3 and 15: entitlements are granted once, only from a clean
/// paid decision, and anything in doubt freezes them for review.
/// </summary>
public sealed class OrderStateMachineTests
{
    private static readonly Guid _orderId = Guid.NewGuid();

    public static TheoryData<OrderState, P, string?, OrderState, EntitlementAction> Mapping => new()
    {
        // AGENTS.md §4.4, row by row, on an order with nothing granted yet.
        { OrderState.AwaitingPayment, P.PaymentSeen, null, OrderState.PaymentSeen, EntitlementAction.None },
        { OrderState.PaymentSeen, P.Confirming, null, OrderState.Confirming, EntitlementAction.None },
        { OrderState.Confirming, P.Paid, null, OrderState.Paid, EntitlementAction.Grant },
        { OrderState.AwaitingPayment, P.Paid, null, OrderState.Paid, EntitlementAction.Grant },
        { OrderState.Expired, P.PaidLate, null, OrderState.PaidLate, EntitlementAction.Grant },
        { OrderState.PaymentSeen, P.ExpiredUnderpaid, null, OrderState.ExpiredUnderpaid, EntitlementAction.None },
        { OrderState.AwaitingPayment, P.Expired, null, OrderState.Expired, EntitlementAction.None },
        { OrderState.Confirming, P.Invalid, ReviewReasons.Invalid, OrderState.Invalid, EntitlementAction.None },
        { OrderState.Confirming, P.Paid, ReviewReasons.ManuallyMarked, OrderState.Paid, EntitlementAction.None },
        { OrderState.Confirming, P.Paid, ReviewReasons.SettlementPolicy, OrderState.Paid, EntitlementAction.None },
        { OrderState.AwaitingPayment, P.Cancelled, null, OrderState.Cancelled, EntitlementAction.None },
    };

    [Theory]
    [MemberData(nameof(Mapping))]
    public void Follows_the_payment_state(OrderState current, P payment, string? reason, OrderState target, EntitlementAction action)
    {
        var transition = OrderStateMachine.Decide(Order(current), Decision(current, payment, reason));

        Assert.Equal((target, action, reason), (transition.Target, transition.Entitlements, transition.ReviewReason));
        Assert.Equal(action == EntitlementAction.Grant, transition.Proof is not null);
    }

    [Fact]
    public void A_backward_move_after_the_grant_freezes_the_entitlements()
    {
        var transition = OrderStateMachine.Decide(Order(OrderState.Paid, granted: true), Decision(OrderState.Paid, P.Invalid, ReviewReasons.Invalid));

        Assert.Equal((OrderState.Invalid, EntitlementAction.Freeze), (transition.Target, transition.Entitlements));
    }

    [Fact]
    public void A_move_off_paid_is_reviewed_even_if_the_payment_side_did_not_flag_it()
    {
        var transition = OrderStateMachine.Decide(Order(OrderState.Paid, granted: true), Decision(OrderState.Paid, P.Confirming, null));

        Assert.Equal((ReviewReasons.UnexpectedTransition, EntitlementAction.Freeze), (transition.ReviewReason, transition.Entitlements));
    }

    [Fact]
    public void An_order_in_review_is_never_granted_automatically()
    {
        var transition = OrderStateMachine.Decide(Order(OrderState.Confirming, inReview: true), Decision(OrderState.Confirming, P.Paid, null));

        Assert.Equal((OrderState.Paid, EntitlementAction.None), (transition.Target, transition.Entitlements));
    }

    [Fact]
    public void A_repeated_settlement_grants_nothing_more()
    {
        var transition = OrderStateMachine.Decide(Order(OrderState.Paid, granted: true), Decision(OrderState.Paid, P.Paid, null));

        Assert.Equal(EntitlementAction.None, transition.Entitlements);
        Assert.False(transition.Changed);
    }

    [Theory]
    [InlineData(P.Expired)]
    [InlineData(P.ExpiredUnderpaid)]
    [InlineData(P.Invalid)]
    [InlineData(P.Cancelled)]
    public void An_order_closed_unpaid_releases_its_fee_reservation(P payment) =>
        Assert.True(OrderStateMachine.Decide(Order(OrderState.AwaitingPayment, reservation: FeeReservation.Held), Decision(OrderState.AwaitingPayment, payment, null)).ReleaseFeeReservation);

    [Fact]
    public void Refusing_checkout_closes_an_unpaid_order_and_releases_the_reservation()
    {
        var transition = OrderStateMachine.RefuseCheckout(Order(OrderState.AwaitingPayment, reservation: FeeReservation.Held), "payout-config-unverified");

        Assert.Equal((OrderState.CheckoutRefused, true), (transition.Target, transition.ReleaseFeeReservation));
        Assert.Throws<InvalidOperationException>(() => OrderStateMachine.RefuseCheckout(Order(OrderState.Confirming), "x"));
    }

    [Fact]
    public void A_payment_on_a_refused_order_goes_to_review()
    {
        var transition = OrderStateMachine.Decide(Order(OrderState.CheckoutRefused), Decision(OrderState.CheckoutRefused, P.Paid, null));

        Assert.Equal((OrderState.CheckoutRefused, EntitlementAction.None), (transition.Target, transition.Entitlements));
        Assert.True(transition.NeedsReview);
    }

    [Fact]
    public void An_operator_can_accept_only_what_the_rail_reports_paid()
    {
        var accepted = OrderStateMachine.OperatorAccept(Order(OrderState.Paid, inReview: true));
        Assert.Equal(EntitlementAction.Grant, accepted.Entitlements);
        Assert.NotNull(accepted.Proof);

        Assert.Equal(EntitlementAction.None, OrderStateMachine.OperatorAccept(Order(OrderState.PaidLate, granted: true, inReview: true)).Entitlements);
        Assert.Throws<InvalidOperationException>(() => OrderStateMachine.OperatorAccept(Order(OrderState.Confirming, inReview: true)));
        Assert.Throws<InvalidOperationException>(() => OrderStateMachine.OperatorAccept(Order(OrderState.Invalid, inReview: true)));
    }

    [Fact]
    public void Unknown_states_go_to_review_and_never_throw()
    {
        var transition = OrderStateMachine.Decide(Order((OrderState)99, granted: true), Decision(OrderState.Paid, P.Paid, null));

        Assert.Equal((ReviewReasons.Unmapped, EntitlementAction.Freeze), (transition.ReviewReason, transition.Entitlements));
    }

    /// <summary>Every combination of order state and payment decision.</summary>
    [Property(MaxTest = 5000)]
    public bool Grants_only_from_a_clean_paid_decision_and_freezes_anything_in_doubt(
        byte rawOrder, byte rawPayment, bool granted, bool inReview, byte rawReservation, byte rawReason, bool overPaid)
    {
        var orderStates = Enum.GetValues<OrderState>();
        var paymentStates = Enum.GetValues<P>();
        string?[] reasons = [null, ReviewReasons.Invalid, ReviewReasons.ManuallyMarked, ReviewReasons.SettlementPolicy, ReviewReasons.UnexpectedTransition];
        var order = Order(orderStates[rawOrder % orderStates.Length], granted, inReview, Enum.GetValues<FeeReservation>()[rawReservation % 4]);
        var payment = paymentStates[rawPayment % paymentStates.Length];
        var reason = reasons[rawReason % reasons.Length];

        var t = OrderStateMachine.Decide(order, new PaymentDecision(P.AwaitingPayment, payment, overPaid, reason));

        var cleanPaid = payment.IsPaid() && reason is null && order.State != OrderState.CheckoutRefused;
        var grant = t.Entitlements == EntitlementAction.Grant;
        var shouldFreeze = granted && (reason is not null || !payment.IsPaid() || order.State == OrderState.CheckoutRefused);
        return grant == (cleanPaid && !granted && !inReview)
            && (t.Proof is not null) == grant
            && (t.Entitlements == EntitlementAction.Freeze) == shouldFreeze
            && (!t.ReleaseFeeReservation || (order.FeeReservation == FeeReservation.Held && !granted && t.Target.IsClosedUnpaid()))
            && (reason is null || t.NeedsReview)
            && t.OverPaid == overPaid;
    }

    private static OrderSnapshot Order(OrderState state, bool granted = false, bool inReview = false, FeeReservation reservation = FeeReservation.None) =>
        new(_orderId, state, inReview, granted, reservation);

    private static PaymentDecision Decision(OrderState current, P target, string? reason) =>
        new(Enum.IsDefined(current) && current != OrderState.CheckoutRefused ? (P)(int)current : P.AwaitingPayment, target, false, reason);
}
