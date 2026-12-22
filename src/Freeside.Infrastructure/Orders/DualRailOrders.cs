using System.Text.Json;
using Freeside.Core.Messaging;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Orders;

/// <summary>
/// Dual-rail orders (#96; project.md §4.2): an order with an on-chain and a Lightning request is
/// paid by whichever settles first, and the other request is then cancelled so the buyer can't
/// pay it too. <see cref="OrderService"/> serializes the two settlements on the order's row lock,
/// so only the first grants the entitlement and the fee; a second payment that lands anyway flags
/// the order overpaid for the developer to refund.
/// <para>
/// Runs in the payment's transaction after <see cref="OrderService"/>. Cancelling calls the rail,
/// so it is queued on the outbox and done by <see cref="DualRailCancelHandler"/> after commit.
/// </para>
/// </summary>
internal sealed class DualRailObserver(FreesideDbContext db, IOutbox outbox) : IPaymentObserver
{
    public const string MessageType = "order.cancel-other-invoices";

    public sealed record CancelOthers(string OrderRef, string PaidInvoiceKey);

    public async Task OnPaymentChangedAsync(PaymentChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!change.Decision.Target.IsPaid() || !Guid.TryParseExact(change.OrderRef, "N", out var orderId))
        {
            return;
        }

        // The order as OrderService just left it in this transaction (EF returns the tracked row).
        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == orderId, cancellationToken).ConfigureAwait(false);
        if (order?.PaidByInvoice != change.InvoiceKey)
        {
            return;
        }

        if (await db.RailInvoices.AnyAsync(i => i.OrderRef == change.OrderRef && !(i.Rail == change.Invoice.Rail.Value && i.ExternalId == change.Invoice.ExternalId), cancellationToken).ConfigureAwait(false))
        {
            outbox.Add(MessageType, JsonSerializer.Serialize(new CancelOthers(change.OrderRef, change.InvoiceKey)), order.CorrelationId);
        }
    }
}

/// <summary>Cancels an order's other open payment requests once one of them has paid it.</summary>
internal sealed partial class DualRailCancelHandler(FreesideDbContext db, PaymentService payments, ILogger<DualRailCancelHandler> logger) : IOutboxHandler
{
    private static readonly PaymentState[] _open = [PaymentState.AwaitingPayment, PaymentState.PaymentSeen, PaymentState.Confirming];

    public string MessageType => DualRailObserver.MessageType;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var request = JsonSerializer.Deserialize<DualRailObserver.CancelOthers>(message.Payload)
            ?? throw new InvalidOperationException("Empty cancel message.");
        var others = await db.RailInvoices.AsNoTracking()
            .Where(i => i.OrderRef == request.OrderRef && _open.Contains(i.State) && !i.CancelRequested)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var invoice in others.Where(i => $"{i.Rail}:{i.ExternalId}" != request.PaidInvoiceKey))
        {
            // A payment already on its way is not stopped by the cancel; if it lands, the order is
            // flagged overpaid and the developer refunds it (project.md §4.2).
            LogCancelling(logger, invoice.Rail, request.OrderRef);
            await payments.CancelAsync(invoice.Ref, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cancelling the {Rail} request of order {OrderRef}: the other rail paid it.")]
    private static partial void LogCancelling(ILogger logger, string rail, string orderRef);
}
