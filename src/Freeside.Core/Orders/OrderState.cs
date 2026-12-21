using Freeside.Core.Payments;

namespace Freeside.Core.Orders;

/// <summary>
/// An order's state (AGENTS.md §4.4). It follows the payment state the rail reports, plus
/// <see cref="CheckoutRefused"/>, for an order closed before any payment request (payments.md §4.3).
/// Stored by name.
/// </summary>
public enum OrderState
{
    AwaitingPayment = 1,
    PaymentSeen = 2,
    Confirming = 3,
    Paid = 4,
    PaidLate = 5,
    ExpiredUnderpaid = 6,
    Expired = 7,
    Invalid = 8,
    Cancelled = 9,
    CheckoutRefused = 10,
}

public static class OrderStates
{
    public static OrderState FromPayment(PaymentState state) => state switch
    {
        PaymentState.AwaitingPayment => OrderState.AwaitingPayment,
        PaymentState.PaymentSeen => OrderState.PaymentSeen,
        PaymentState.Confirming => OrderState.Confirming,
        PaymentState.Paid => OrderState.Paid,
        PaymentState.PaidLate => OrderState.PaidLate,
        PaymentState.ExpiredUnderpaid => OrderState.ExpiredUnderpaid,
        PaymentState.Expired => OrderState.Expired,
        PaymentState.Invalid => OrderState.Invalid,
        PaymentState.Cancelled => OrderState.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown payment state."),
    };

    public static bool IsPaid(this OrderState state) => state is OrderState.Paid or OrderState.PaidLate;

    /// <summary>Closed without payment: any fee reservation is released (project.md §4.5).</summary>
    public static bool IsClosedUnpaid(this OrderState state) =>
        state is OrderState.Expired or OrderState.ExpiredUnderpaid or OrderState.Invalid or OrderState.Cancelled or OrderState.CheckoutRefused;
}

public enum EntitlementStatus
{
    Active = 1,

    /// <summary>Under review (AGENTS.md §5.1): no downloads until an operator decides.</summary>
    Frozen = 2,

    /// <summary>Final.</summary>
    Revoked = 3,
}

/// <summary>Where the order's fee reservation stands (project.md §4.5 step 1, #112 decides when one is taken).</summary>
public enum FeeReservation
{
    None = 1,
    Held = 2,

    /// <summary>The order was paid and the fee recorded against the reservation.</summary>
    Consumed = 3,

    Released = 4,
}
