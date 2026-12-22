using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>A BTCPay webhook's routing fields. Never payment state: that comes from a re-fetch (AGENTS.md §4.6).</summary>
public sealed record BtcpayWebhookEnvelope(
    string DeliveryId,
    string? OriginalDeliveryId,
    string Type,
    string? StoreId,
    string? InvoiceId,
    string? CorrelationId)
{
    /// <summary>A redelivery keeps the original's ID, so both count as one delivery.</summary>
    public string DedupeKey => OriginalDeliveryId ?? DeliveryId;

    public bool IsInvoiceEvent => Type.StartsWith("Invoice", StringComparison.Ordinal);
}

/// <summary>
/// Verifies and reads BTCPay webhooks (AGENTS.md §2, invariant 6). BTCPay (2.4.4 through 2.5.1) signs the exact
/// body bytes with HMAC-SHA256 keyed by the UTF-8 secret, in <c>BTCPay-Sig: sha256=&lt;hex&gt;</c>.
/// It signs with an empty key when a webhook has no secret, so a missing or empty secret here
/// rejects everything.
/// </summary>
public static class BtcpayWebhook
{
    public const string SignatureHeader = "BTCPay-Sig";

    /// <summary>The inbox source for BTCPay webhooks.</summary>
    public const string InboxSource = "btcpay";

    private const string _prefix = "sha256=";

    public static bool IsValidSignature(ReadOnlySpan<byte> body, string? header, string? secret)
    {
        if (string.IsNullOrEmpty(secret) || header is null || !header.StartsWith(_prefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] claimed;
        try
        {
            claimed = Convert.FromHexString(header.AsSpan(_prefix.Length));
        }
        catch (FormatException)
        {
            return false;
        }

        Span<byte> actual = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body, actual);
        return claimed.Length == actual.Length && CryptographicOperations.FixedTimeEquals(actual, claimed);
    }

    /// <summary>Null when the body isn't a webhook event.</summary>
    /// <summary>The app's webhook route; each store's webhook in BTCPay points at it.</summary>
    public const string RouteTemplate = "/webhooks/btcpay/{storeId}";

    /// <summary>BTCPay's test deliveries carry an invoice ID like <c>__test__&lt;guid&gt;__test__</c>.</summary>
    public const string TestInvoicePrefix = "__test__";

    public static string RoutePathFor(string storeId) => RouteTemplate.Replace("{storeId}", Uri.EscapeDataString(storeId), StringComparison.Ordinal);

    public static BtcpayWebhookEnvelope? Parse(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || String(root, "deliveryId") is not { Length: > 0 } deliveryId
                || String(root, "type") is not { Length: > 0 } type)
            {
                return null;
            }

            var correlationId = root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
                ? String(metadata, BtcpayOnchainRail.CorrelationIdKey)
                : null;
            return new BtcpayWebhookEnvelope(
                deliveryId,
                String(root, "originalDeliveryId"),
                type,
                String(root, "storeId"),
                String(root, "invoiceId"),
                correlationId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
