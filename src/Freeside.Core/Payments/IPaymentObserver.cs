namespace Freeside.Core.Payments;

/// <summary>
/// A payment's state changed after a re-fetch from its rail (AGENTS.md §4.6). Observers run
/// inside the same transaction as the change and its ledger entry, so whatever they write commits
/// with it or not at all (project.md §4.5 step 4). An observer that throws rolls the change back,
/// and the caller retries.
/// </summary>
public interface IPaymentObserver
{
    Task OnPaymentChangedAsync(PaymentChange change, CancellationToken cancellationToken);
}

/// <param name="Invoice">The rail invoice that changed.</param>
/// <param name="OrderRef">The order reference the invoice was created with.</param>
/// <param name="Decision">The state machine's decision, already applied to the invoice.</param>
/// <param name="Source">What triggered the re-fetch, for example "btcpay-webhook" or "reconciliation".</param>
/// <param name="SourceEventId">The source's event ID, if any.</param>
public sealed record PaymentChange(RailInvoiceRef Invoice, string OrderRef, PaymentDecision Decision, string Source, string? SourceEventId)
{
    public string InvoiceKey => $"{Invoice.Rail}:{Invoice.ExternalId}";
}
