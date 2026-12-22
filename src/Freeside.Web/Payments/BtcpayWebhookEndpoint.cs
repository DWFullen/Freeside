using Freeside.Infrastructure.Observability;
using System.Text;
using Freeside.Core.Messaging;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Payments;

/// <summary>
/// <c>POST /webhooks/btcpay/{storeId}</c> (AGENTS.md §2, invariant 6; §4.6). Verifies the signature
/// over the raw body with the store's secret, stores the event in the inbox, and acknowledges. The
/// worker re-fetches the invoice before anything changes; nothing in the body is trusted for state.
/// </summary>
internal static partial class BtcpayWebhookEndpoint
{
    /// <summary>The inbox's limit. BTCPay's invoice events are a few kilobytes.</summary>
    public const int MaxBodyBytes = 1_000_000;

    public const string Route = BtcpayWebhook.RouteTemplate;

    // The inbox's column limits (PR 5); anything longer isn't a BTCPay event.
    private const int _maxKeyLength = 200;
    private const int _maxTypeLength = 100;
    private const int _maxCorrelationIdLength = 128;

    public static IEndpointRouteBuilder MapBtcpayWebhooks(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Route, HandleAsync);
        return endpoints;
    }

    private static async Task<IResult> HandleAsync(
        string storeId,
        HttpRequest request,
        IOptionsMonitor<BtcpayOptions> options,
        IInbox inbox,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var logger = loggers.CreateLogger(typeof(BtcpayWebhookEndpoint).FullName!);
        var body = await ReadBodyAsync(request, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            LogRejected(logger, storeId, "body over the size limit");
            PaymentMetrics.WebhookRejected(BtcpayWebhook.InboxSource, "too-large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var secret = options.CurrentValue.Stores
            .FirstOrDefault(store => string.Equals(store.StoreId, storeId, StringComparison.Ordinal))?.WebhookSecret;
        if (!BtcpayWebhook.IsValidSignature(body, request.Headers[BtcpayWebhook.SignatureHeader], secret))
        {
            // Not retried by BTCPay (it retries only 5xx, 408, 429 and network errors).
            LogRejected(logger, storeId, secret is null ? "unknown store or no secret" : "bad signature");
            PaymentMetrics.WebhookRejected(BtcpayWebhook.InboxSource, secret is null ? "unknown-store" : "bad-signature");
            return Results.Unauthorized();
        }

        var envelope = BtcpayWebhook.Parse(body);
        if (envelope is null
            || envelope.DedupeKey.Length > _maxKeyLength
            || envelope.Type.Length > _maxTypeLength
            || (envelope.StoreId is not null && envelope.StoreId != storeId))
        {
            LogRejected(logger, storeId, "not a webhook event for this store");
            PaymentMetrics.WebhookRejected(BtcpayWebhook.InboxSource, "malformed");
            return Results.BadRequest();
        }

        // A test delivery from BTCPay (the connection check, #38, or the BTCPay UI): acknowledged,
        // never queued, because there is no such invoice to re-fetch.
        if (envelope.InvoiceId?.StartsWith(BtcpayWebhook.TestInvoicePrefix, StringComparison.Ordinal) == true)
        {
            LogAccepted(logger, envelope.DeliveryId, envelope.Type, null, "test delivery, not queued");
            return Results.Ok();
        }

        if (!envelope.IsInvoiceEvent)
        {
            LogAccepted(logger, envelope.DeliveryId, envelope.Type, null, "ignored, not an invoice event");
            return Results.Ok();
        }

        if (string.IsNullOrEmpty(envelope.InvoiceId))
        {
            LogRejected(logger, storeId, "invoice event without an invoice ID");
            PaymentMetrics.WebhookRejected(BtcpayWebhook.InboxSource, "no-invoice");
            return Results.BadRequest();
        }

        // Persist, then acknowledge. A database failure is a 500, which BTCPay retries.
        var stored = await inbox.AcceptAsync(
            BtcpayWebhook.InboxSource,
            envelope.DedupeKey,
            envelope.Type,
            Encoding.UTF8.GetString(body),
            UsableCorrelationId(envelope.CorrelationId),
            cancellationToken).ConfigureAwait(false);
        LogAccepted(logger, envelope.DeliveryId, envelope.Type, envelope.InvoiceId, stored ? "stored" : "duplicate, already stored");
        return Results.Ok();
    }

    /// <summary>Null when the body is over <see cref="MaxBodyBytes"/>.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // The correlation ID only threads logs together, so a malformed one is dropped, not refused.
    private static string? UsableCorrelationId(string? value) =>
        value is { Length: > 0 and <= _maxCorrelationIdLength } && value.Trim().Length == value.Length ? value : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "BTCPay webhook for store {StoreId} rejected: {Reason}.")]
    private static partial void LogRejected(ILogger logger, string storeId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "BTCPay webhook {DeliveryId} ({Type}) for invoice {InvoiceId}: {Outcome}.")]
    private static partial void LogAccepted(ILogger logger, string deliveryId, string type, string? invoiceId, string outcome);
}
