using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Payments;

/// <summary>
/// Creates rail invoices and keeps their payment state in step with the rail. State only ever comes
/// from re-fetching the invoice (AGENTS.md §4.6); webhooks and polls just say when. Each change is
/// one transaction: the row, its ledger entry (invariant 7) and whatever the
/// <see cref="IPaymentObserver"/>s write (the order and its entitlements), idempotent on the target state.
/// </summary>
public sealed class PaymentService(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IEnumerable<IPaymentRail> rails,
    IEnumerable<IPaymentObserver> observers,
    TimeProvider time,
    ILogger<PaymentService> logger)
{
    public const string SubjectType = "rail-invoice";
    public const string SystemActor = "system";

    public async Task<RailInvoice> CreateAsync(
        RailRoute route, string orderRef, MilliSats amount, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(route);
        var invoice = await route.Rail.CreateAsync(new PaymentRequestSpec(route.Account, orderRef, amount, correlationId), cancellationToken)
            .ConfigureAwait(false);

        var now = time.GetUtcNow();
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                db.RailInvoices.Add(new RailInvoiceRecord
                {
                    Rail = invoice.Ref.Rail.Value,
                    Account = invoice.Ref.Account,
                    ExternalId = invoice.Ref.ExternalId,
                    OrderRef = orderRef,
                    State = PaymentStateMachine.Initial,
                    Amount = amount,
                    Destination = invoice.Destination.Length <= RailInvoiceRecordConfiguration.MaxDestinationLength ? invoice.Destination : null,
                    ExpiresAt = invoice.ExpiresAt,
                    CorrelationId = correlationId,
                    UpdatedAt = now,
                });
                await ledger.AppendAsync(
                    Entry(invoice.Ref, "payment.created", null, PaymentStateMachine.Initial, amount, correlationId, route.Rail.Id.Value, null, null, "created"),
                    ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        Observability.PaymentMetrics.InvoiceCreated(route.Rail.Id);
        return invoice;
    }

    /// <summary>
    /// Re-fetches the invoice from its rail and applies it. Returns null for an invoice this
    /// platform didn't create. Throws while the rail is unreachable, so the caller retries.
    /// </summary>
    public async Task<PaymentDecision?> RefreshAsync(
        RailInvoiceRef invoice, string source, string? sourceEventId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var correlationId = await db.RailInvoices.AsNoTracking()
            .Where(r => r.Rail == invoice.Rail.Value && r.ExternalId == invoice.ExternalId)
            .Select(r => r.CorrelationId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (correlationId is null)
        {
            PaymentLog.UnknownInvoice(logger, invoice.Rail.Value, invoice.ExternalId);
            return null;
        }

        // A poll or a cancel has no inbox row to carry the sale's ID, so take it from the invoice.
        using var correlation = Observability.Correlation.Begin(logger, correlationId);

        var snapshot = await Rail(invoice.Rail).GetAsync(invoice, cancellationToken).ConfigureAwait(false);
        PaymentDecision? decision = null;
        TimeSpan? sinceFirstSeen = null;
        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    var record = await LockAsync(invoice, ct).ConfigureAwait(false);
                    var conditions = snapshot.Conditions | (record.CancelRequested ? RailInvoiceConditions.CancelledByUs : RailInvoiceConditions.None);
                    decision = PaymentStateMachine.Decide(record.State, snapshot with { Conditions = conditions });
                    sinceFirstSeen = decision.Changed && decision.Target is PaymentState.Paid or PaymentState.PaidLate
                        ? await SinceFirstSeenAsync(record, ct).ConfigureAwait(false)
                        : null;
                    await ApplyAsync(record, decision, source, sourceEventId, ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            // After the commit, so a rolled-back move is never counted.
            if (decision is { Changed: true })
            {
                Observability.PaymentMetrics.InvoiceState(invoice.Rail, decision.Target);
                if (sinceFirstSeen is { } elapsed)
                {
                    Observability.PaymentMetrics.PaymentToEntitlement(invoice.Rail, elapsed);
                }
            }
        }
        catch (DuplicateLedgerEntryException)
        {
            // Rolled back: this move was applied before, for example Settled → Invalid → Settled.
            // The row keeps its current state, in review if it was (invariant 15).
            PaymentLog.AlreadyApplied(logger, invoice.Rail.Value, invoice.ExternalId, decision?.Target);
        }

        return decision;
    }

    /// <summary>Records that we asked for the cancel, then asks the rail, then re-fetches.</summary>
    public async Task CancelAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var record = await LockAsync(invoice, ct).ConfigureAwait(false);
                if (record.CancelRequested)
                {
                    return;
                }

                record.CancelRequested = true;
                record.UpdatedAt = time.GetUtcNow();
                await ledger.AppendAsync(
                    Entry(invoice, "payment.cancel-requested", record.State, record.State, record.Amount, record.CorrelationId, SystemActor, null, null, "cancel-requested"),
                    ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        await Rail(invoice.Rail).CancelAsync(invoice, cancellationToken).ConfigureAwait(false);
        await RefreshAsync(invoice, "cancel", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyAsync(RailInvoiceRecord record, PaymentDecision decision, string source, string? sourceEventId, CancellationToken ct)
    {
        var newReview = decision.NeedsReview && !(record.NeedsReview && record.ReviewReason == decision.ReviewReason);
        var newOverPayment = decision.OverPaid && !record.OverPaid;
        var entries = new List<LedgerEntry>();
        if (decision.Changed)
        {
            entries.Add(Entry(record.Ref, "payment.state", record.State, decision.Target, record.Amount, record.CorrelationId, source, sourceEventId, decision.ReviewReason, decision.Target.ToString()));
        }
        else if (newReview)
        {
            entries.Add(Entry(record.Ref, "payment.review", record.State, record.State, record.Amount, record.CorrelationId, source, sourceEventId, decision.ReviewReason, "review:" + decision.ReviewReason));
        }

        if (newOverPayment && !decision.Changed)
        {
            entries.Add(Entry(record.Ref, "payment.over-paid", record.State, record.State, record.Amount, record.CorrelationId, source, sourceEventId, null, "over-paid"));
        }

        if (entries.Count == 0)
        {
            return;
        }

        record.State = decision.Target;
        record.OverPaid |= decision.OverPaid;
        if (decision.NeedsReview)
        {
            record.NeedsReview = true;
            record.ReviewReason = decision.ReviewReason;
            PaymentLog.SentToReview(logger, record.Rail, record.ExternalId, decision.Current, decision.Target, decision.ReviewReason!);
        }

        record.UpdatedAt = time.GetUtcNow();
        foreach (var entry in entries)
        {
            await ledger.AppendAsync(entry, ct).ConfigureAwait(false);
        }

        var change = new PaymentChange(record.Ref, record.OrderRef, decision, source, sourceEventId);
        foreach (var observer in observers)
        {
            await observer.OnPaymentChangedAsync(change, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// How long since the platform first saw money for this invoice, from its ledger: the move to
    /// PaymentSeen or Confirming. Null when it went straight to Paid (Lightning), where the only
    /// wait is the webhook's, which the queue-lag metric already covers.
    /// </summary>
    private async Task<TimeSpan?> SinceFirstSeenAsync(RailInvoiceRecord record, CancellationToken ct)
    {
        var subject = $"{record.Rail}:{record.ExternalId}";
        string[] seen = [nameof(PaymentState.PaymentSeen), nameof(PaymentState.Confirming)];
        var first = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && e.EntryType == "payment.state" && seen.Contains(e.NextState))
            .OrderBy(e => e.OccurredAt)
            .Select(e => (DateTimeOffset?)e.OccurredAt)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return first is { } at ? time.GetUtcNow() - at : null;
    }

    private async Task<RailInvoiceRecord> LockAsync(RailInvoiceRef invoice, CancellationToken ct)
    {
        // FOR UPDATE: two deliveries for one invoice are applied one after the other.
        var records = await db.RailInvoices
            .FromSql($"SELECT * FROM rail_invoices WHERE rail = {invoice.Rail.Value} AND external_id = {invoice.ExternalId} FOR UPDATE")
            .ToListAsync(ct).ConfigureAwait(false);
        var record = records.SingleOrDefault()
            ?? throw new InvalidOperationException($"No rail invoice {invoice.Rail}:{invoice.ExternalId}.");
        return record.Account == invoice.Account
            ? record
            : throw new InvalidOperationException($"Rail invoice {invoice.Rail}:{invoice.ExternalId} belongs to another account.");
    }

    private IPaymentRail Rail(RailId id) =>
        rails.FirstOrDefault(r => r.Id == id) ?? throw new InvalidOperationException($"The {id} rail isn't configured.");

    private LedgerEntry Entry(
        RailInvoiceRef invoice,
        string entryType,
        PaymentState? previous,
        PaymentState next,
        MilliSats amount,
        string correlationId,
        string source,
        string? sourceEventId,
        string? reason,
        string idempotencySuffix) => new()
        {
            OccurredAt = time.GetUtcNow(),
            EntryType = entryType,
            SubjectType = SubjectType,
            SubjectId = $"{invoice.Rail}:{invoice.ExternalId}",
            PreviousState = previous?.ToString(),
            NextState = next.ToString(),
            Amount = amount,
            Source = source,
            SourceEventId = sourceEventId,
            Actor = SystemActor,
            Reason = reason,
            CorrelationId = correlationId,
            IdempotencyKey = $"payment:{invoice.Rail}:{invoice.ExternalId}:{idempotencySuffix}",
        };
}

internal static partial class PaymentLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Rail} invoice {InvoiceId} wasn't created by this platform; ignoring it.")]
    public static partial void UnknownInvoice(ILogger logger, string rail, string invoiceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Rail} invoice {InvoiceId}: the move to {Target} was applied before; nothing changed.")]
    public static partial void AlreadyApplied(ILogger logger, string rail, string invoiceId, PaymentState? target);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Rail} invoice {InvoiceId} ({Current} → {Target}) sent to manual review: {Reason}.")]
    public static partial void SentToReview(ILogger logger, string rail, string invoiceId, PaymentState current, PaymentState target, string reason);
}
