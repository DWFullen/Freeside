using Freeside.Core.Catalog;
using Freeside.Core.Orders;

namespace Freeside.Core.Refunds;

/// <summary>Where a refund request stands (project.md §4.7).</summary>
public enum RefundStatus
{
    /// <summary>Waiting for the developer. The SLA clock runs.</summary>
    Requested = 1,

    /// <summary>The developer agreed. The entitlement is frozen.</summary>
    Approved = 2,

    /// <summary>The developer recorded a payment. Waiting for it to be confirmed.</summary>
    Sent = 3,

    /// <summary>The refund is confirmed, the entitlement revoked and the fee credited back. Final.</summary>
    Completed = 4,

    /// <summary>The developer declined a request that wasn't floor-eligible. Final.</summary>
    Declined = 5,
}

/// <summary>Why the buyer may have this refund.</summary>
public enum RefundEligibility
{
    /// <summary>Within the platform's 30-day floor, and the buyer is in good standing. The developer must refund (§4.7).</summary>
    Floor = 1,

    /// <summary>Past the floor but within the developer's longer window. The developer offered it, so they must honour it.</summary>
    DeveloperWindow = 2,

    /// <summary>The buyer lost automatic eligibility to the abuse controls. The developer decides.</summary>
    Discretionary = 3,
}

/// <summary>What kind of destination the buyer gave.</summary>
public enum RefundDestinationKind
{
    OnchainAddress = 1,
    LightningAddress = 2,
    LightningInvoice = 3,
}

/// <summary>
/// A buyer's request to be refunded one purchase (#117; project.md §4.7, AGENTS.md §4.8). The buyer
/// supplies the destination; the platform never sends money and never refunds to the paying
/// address (invariant 11). The amount is the sats paid on the order line, fixed at request time.
/// </summary>
public sealed class RefundRequest
{
    public const int MaxDestinationLength = 2_000;
    public const int MaxNoteLength = 1_000;

    /// <summary>How long the developer has to act on a request (§4.7, <i>Default</i>: 7 days).</summary>
    public static readonly TimeSpan Sla = TimeSpan.FromDays(7);

    private RefundRequest()
    {
        HolderId = "";
        Destination = "";
    }

    private RefundRequest(Guid id, Order order, OrderLine line, Entitlement entitlement, RefundEligibility eligibility, RefundDestinationKind kind, string destination, string? note, DateTimeOffset now)
    {
        Id = id;
        OrderId = order.Id;
        EntitlementId = entitlement.Id;
        DeveloperId = order.DeveloperId;
        TitleId = line.TitleId;
        HolderKind = entitlement.HolderKind;
        HolderId = entitlement.HolderId;
        AmountMsat = line.AmountMsat;
        UsdMinor = line.UsdMinor;
        FeeMinor = order.FeeMinor;
        Eligibility = eligibility;
        DestinationKind = kind;
        Destination = destination;
        BuyerNote = Text.Optional(note, MaxNoteLength, nameof(note));
        Status = RefundStatus.Requested;
        RequestedAt = UpdatedAt = Text.Utc(now, nameof(now));
        DueAt = RequestedAt + Sla;
    }

    public Guid Id { get; private set; }

    public Guid OrderId { get; private set; }

    public Guid EntitlementId { get; private set; }

    public Guid DeveloperId { get; private set; }

    public Guid TitleId { get; private set; }

    public HolderKind HolderKind { get; private set; }

    public string HolderId { get; private set; }

    /// <summary>What the developer sends back: the sats the buyer paid for this line.</summary>
    public long AmountMsat { get; private set; }

    /// <summary>The line's USD value at the order's locked rate, for display and reporting.</summary>
    public long UsdMinor { get; private set; }

    /// <summary>The platform fee charged on the order; credited back when the refund completes.</summary>
    public long FeeMinor { get; private set; }

    public RefundEligibility Eligibility { get; private set; }

    /// <summary>The developer has to refund (floor or their own window); only discretionary requests can be declined.</summary>
    public bool IsOwed => Eligibility != RefundEligibility.Discretionary;

    public RefundDestinationKind DestinationKind { get; private set; }

    /// <summary>The buyer's destination. Personal financial data: shown only to the developer handling it, never logged.</summary>
    public string Destination { get; private set; }

    public string? BuyerNote { get; private set; }

    public RefundStatus Status { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    /// <summary>When the developer must have sent the refund (<see cref="Sla"/>).</summary>
    public DateTimeOffset DueAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsOpen => Status is RefundStatus.Requested or RefundStatus.Approved or RefundStatus.Sent;

    public static RefundRequest Open(Order order, OrderLine line, Entitlement entitlement, RefundEligibility eligibility, RefundDestinationKind kind, string destination, string? note, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(entitlement);
        if (!order.State.IsPaid() || line.OrderId != order.Id || entitlement.OrderLineId != line.Id)
        {
            throw new ArgumentException("A refund needs a paid order line and its entitlement.");
        }

        return new RefundRequest(Guid.NewGuid(), order, line, entitlement, eligibility, kind, Text.Required(destination, MaxDestinationLength, nameof(destination)), note, now);
    }
}
