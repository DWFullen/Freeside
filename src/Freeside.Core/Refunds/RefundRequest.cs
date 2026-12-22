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

/// <summary>What the developer recorded as the refund payment.</summary>
public enum RefundProofKind
{
    /// <summary>A signed on-chain transaction paying the buyer's address; <c>Proof</c> is its txid.</summary>
    OnchainTransaction = 1,

    /// <summary>A paid Lightning invoice; <c>Proof</c> is the preimage, which hashes to the invoice's payment hash.</summary>
    LightningPreimage = 2,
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
        // The fee is the order's; for an order of several lines, this line's share, rounded down.
        FeeMinor = order.UsdMinor == 0 ? 0 : checked(order.FeeMinor * line.UsdMinor / order.UsdMinor);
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

    public DateTimeOffset? ApprovedAt { get; private set; }

    public string? DeclineReason { get; private set; }

    public RefundProofKind? ProofKind { get; private set; }

    /// <summary>The txid, or the preimage in hex.</summary>
    public string? Proof { get; private set; }

    /// <summary>For a Lightning Address, the invoice the developer paid.</summary>
    public string? PaidInvoice { get; private set; }

    public DateTimeOffset? SentAt { get; private set; }

    /// <summary>
    /// When a sent refund counts as received if the buyer hasn't said otherwise. Null when the proof
    /// alone settles it (a preimage for the buyer's own invoice).
    /// </summary>
    public DateTimeOffset? ConfirmBy { get; private set; }

    /// <summary>The buyer says a sent refund hasn't arrived. Stops automatic confirmation until reviewed.</summary>
    public bool Disputed { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>When the developer was warned the SLA is close (#119).</summary>
    public DateTimeOffset? SlaWarnedAt { get; private set; }

    /// <summary>When this request cost the developer a strike for missing the SLA (#119). At most one per request.</summary>
    public DateTimeOffset? StruckAt { get; private set; }

    /// <summary>Owed and not yet sent: the developer still has to act.</summary>
    public bool AwaitsDeveloper => IsOwed && Status is RefundStatus.Requested or RefundStatus.Approved;

    public void MarkSlaWarned(DateTimeOffset now) => SlaWarnedAt ??= Text.Utc(now, nameof(now));

    /// <summary>Records the strike. Returns false if this request already gave one or doesn't owe one.</summary>
    public bool Strike(DateTimeOffset now)
    {
        if (StruckAt is not null || !AwaitsDeveloper || now < DueAt)
        {
            return false;
        }

        StruckAt = UpdatedAt = Text.Utc(now, nameof(now));
        return true;
    }

    /// <summary>How long a buyer has to say a sent refund didn't arrive before it counts as received.</summary>
    public static readonly TimeSpan ConfirmationWindow = TimeSpan.FromDays(7);

    public const int MaxDeclineReasonLength = 1_000;

    /// <summary>The developer agrees to refund. The service freezes the entitlement in the same transaction.</summary>
    public void Approve(DateTimeOffset now)
    {
        Require(RefundStatus.Requested, "approved");
        Status = RefundStatus.Approved;
        ApprovedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>Only a discretionary request can be declined; an owed one must be refunded (§4.7).</summary>
    public void Decline(string reason, DateTimeOffset now)
    {
        Require(RefundStatus.Requested, "declined");
        if (IsOwed)
        {
            throw new InvalidOperationException("This refund is owed under the refund policy, so it can't be declined.");
        }

        DeclineReason = Text.Required(reason, MaxDeclineReasonLength, nameof(reason));
        Status = RefundStatus.Declined;
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>Records the payment. <paramref name="settled"/> when the proof itself shows the buyer was paid.</summary>
    public void RecordSent(RefundProofKind kind, string proof, string? paidInvoice, bool settled, DateTimeOffset now)
    {
        Require(RefundStatus.Approved, "marked sent");
        ProofKind = kind;
        Proof = Text.Required(proof, 128, nameof(proof));
        PaidInvoice = Text.Optional(paidInvoice, MaxDestinationLength, nameof(paidInvoice));
        Status = RefundStatus.Sent;
        SentAt = UpdatedAt = Text.Utc(now, nameof(now));
        ConfirmBy = settled ? null : SentAt + ConfirmationWindow;
    }

    public void Dispute(DateTimeOffset now)
    {
        Require(RefundStatus.Sent, "disputed");
        Disputed = true;
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>Closes the case. The service revokes the entitlement and credits the fee back first.</summary>
    public void Complete(DateTimeOffset now)
    {
        Require(RefundStatus.Sent, "completed");
        Status = RefundStatus.Completed;
        CompletedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    private void Require(RefundStatus status, string action)
    {
        if (Status != status)
        {
            throw new InvalidOperationException($"A {Status.ToString().ToLowerInvariant()} refund can't be {action}.");
        }
    }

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
