using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Freeside.Core.Orders;

/// <summary>
/// A purchase receipt (project.md §7): order, titles, version scope, a hash of the buyer's
/// identifier, and the time. Issued in the same transaction as the entitlements (§4.5 step 4).
/// The payload is fixed when issued; the platform's signature over it is added by #102 once the
/// key type and custody are decided (#15).
/// </summary>
public sealed class Receipt
{
    public const int Version = 1;

    private Receipt()
    {
        Payload = "";
    }

    private Receipt(Guid id, Guid orderId, string payload, DateTimeOffset issuedAt)
    {
        Id = id;
        OrderId = orderId;
        Payload = payload;
        IssuedAt = issuedAt;
    }

    public Guid Id { get; private set; }

    public Guid OrderId { get; private set; }

    /// <summary>Compact JSON with keys in a fixed order, so the same receipt always has the same bytes.</summary>
    public string Payload { get; private set; }

    public DateTimeOffset IssuedAt { get; private set; }

    public static Receipt Issue(Order order, IReadOnlyList<OrderLine> lines, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(lines);
        var id = Guid.NewGuid();

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("v", Version);
            json.WriteString("receipt", id.ToString("D"));
            json.WriteString("order", order.Id.ToString("D"));
            json.WriteString("developer", order.DeveloperId.ToString("D"));
            json.WriteString("holder", order.Holder.ReceiptHash());
            json.WriteStartArray("lines");
            foreach (var line in lines.OrderBy(l => l.TitleId))
            {
                json.WriteStartObject();
                json.WriteString("title", line.TitleId.ToString("D"));
                json.WriteString("version_scope", line.VersionScope);
                json.WriteNumber("usd_minor", line.UsdMinor);
                json.WriteNumber("amount_msat", line.AmountMsat);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteNumber("usd_minor", order.UsdMinor);
            json.WriteNumber("amount_msat", order.AmountMsat);
            json.WriteString("rate", order.Rate);
            json.WriteString("rate_source", order.RateSource);
            json.WriteString("issued_at", now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
            json.WriteEndObject();
        }

        return new Receipt(id, order.Id, Encoding.UTF8.GetString(buffer.ToArray()), now);
    }
}
