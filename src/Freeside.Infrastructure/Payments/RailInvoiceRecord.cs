using Freeside.Core.Monetary;
using Freeside.Core.Payments;

namespace Freeside.Infrastructure.Payments;

/// <summary>
/// An invoice created on a rail, and its payment state. The rail is authoritative for payment
/// state; this row follows it, one re-fetch at a time, and every change is also a ledger entry
/// (AGENTS.md §2, invariants 2 and 7). Holds no buyer data (invariant 10).
/// </summary>
internal sealed class RailInvoiceRecord
{
    public long Id { get; set; }

    public string Rail { get; set; } = "";

    /// <summary>The account the invoice pays into: a BTCPay store ID, a Strike handle.</summary>
    public string Account { get; set; } = "";

    public string ExternalId { get; set; } = "";

    /// <summary>Opaque until orders exist (Phase 1).</summary>
    public string OrderRef { get; set; } = "";

    public PaymentState State { get; set; }

    public MilliSats Amount { get; set; }

    /// <summary>
    /// Where the buyer pays: an on-chain address or a BOLT11 invoice, shown again if the buyer
    /// reloads checkout (#91). Null for invoices made before it was kept.
    /// </summary>
    public string? Destination { get; set; }

    /// <summary>When the rail stops accepting payment, as the rail reported it (AGENTS.md §4.4).</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public bool OverPaid { get; set; }

    /// <summary>Frozen for manual review (AGENTS.md §2, invariant 15). Only an operator clears it.</summary>
    public bool NeedsReview { get; set; }

    public string? ReviewReason { get; set; }

    public bool CancelRequested { get; set; }

    public string CorrelationId { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public RailInvoiceRef Ref => new(new RailId(Rail), Account, ExternalId);
}
