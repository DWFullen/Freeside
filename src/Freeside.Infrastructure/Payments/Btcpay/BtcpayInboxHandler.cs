using System.Text;
using Freeside.Core.Messaging;
using Freeside.Core.Payments;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>
/// Handles BTCPay webhooks from the inbox: reads only which invoice changed, then re-fetches it
/// (AGENTS.md §4.6). An unreachable BTCPay throws, so the inbox retries with backoff.
/// </summary>
internal sealed class BtcpayInboxHandler(PaymentService payments) : IInboxHandler
{
    public string Source => BtcpayWebhook.InboxSource;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var envelope = BtcpayWebhook.Parse(Encoding.UTF8.GetBytes(message.Payload));
        if (envelope is not { StoreId: { Length: > 0 } storeId, InvoiceId: { Length: > 0 } invoiceId })
        {
            throw new InvalidOperationException($"Inbox message {message.Id} isn't a BTCPay invoice event.");
        }

        await payments.RefreshAsync(
            new RailInvoiceRef(RailId.BtcpayOnchain, storeId, invoiceId),
            BtcpayWebhook.InboxSource,
            envelope.DeliveryId,
            cancellationToken).ConfigureAwait(false);
    }
}
