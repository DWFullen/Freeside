using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Freeside.Core.Bitcoin;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>
/// Answers Greenfield requests the way BTCPay 2.5.1 does (shapes copied from the regtest stack),
/// with whatever state a test sets.
/// </summary>
internal sealed class StubBtcpay : HttpMessageHandler
{
    public const string BaseUrl = "http://btcpay.test/";
    public const string StoreId = "store-1";
    public const string RegtestAddress = "bcrt1qqzqqwzg538wa738crgfsvq64j24pxqv3ufjme3";
    public const string SignetAddress = "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx";

    public bool Synchronized { get; set; } = true;

    public string StoreSpeedPolicy { get; set; } = "MediumSpeed";

    public string Destination { get; set; } = RegtestAddress;

    public string Due { get; set; } = "0.001";

    /// <summary>When set, every request answers with this status and an API error.</summary>
    public HttpStatusCode? FailWith { get; set; }

    public ConcurrentDictionary<string, Invoice> Invoices { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    public sealed record Invoice(string StoreId, string Status, string AdditionalStatus, string? SpeedPolicy);

    /// <summary>The rail on this stub, on <paramref name="network"/>.</summary>
    public BtcpayOnchainRail Rail(RailHealth health, BitcoinNetwork network = BitcoinNetwork.Regtest) =>
        new(Clients(), Bitcoin(network), health, NullLogger<BtcpayOnchainRail>.Instance);

    public BtcpayClientFactory Clients(BtcpayOptions? options = null) =>
        new(new SingleClientFactory(this), new OptionsBox<BtcpayOptions>(options ?? Options()));

    public static BtcpayOptions Options() => new()
    {
        BaseUrl = BaseUrl,
        ApiKey = "test-key",
        Stores = [new BtcpayStoreOptions { StoreId = StoreId, WebhookSecret = BtcpayFixtures.Secret }],
    };

    public static IOptions<BitcoinOptions> Bitcoin(BitcoinNetwork network) =>
        Microsoft.Extensions.Options.Options.Create(new BitcoinOptions { Network = network.ToString().ToLowerInvariant() });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue((request.Method, path, body));
        if (FailWith is { } status)
        {
            return Json(status, """{"code":"unauthenticated","message":"Authentication is required"}""");
        }

        var parts = path.Trim('/').Split('/');
        return (request.Method.Method, parts) switch
        {
            ("GET", ["api", "v1", "health"]) => Json(HttpStatusCode.OK, $$"""{"synchronized":{{(Synchronized ? "true" : "false")}}}"""),
            ("GET", ["api", "v1", "stores", var store]) => Json(HttpStatusCode.OK, $$"""{"id":"{{store}}","name":"stub","speedPolicy":"{{StoreSpeedPolicy}}"}"""),
            ("POST", ["api", "v1", "stores", StoreId, "invoices"]) => CreateInvoice(StoreId),
            ("GET", ["api", "v1", "stores", var store, "invoices"]) => Json(HttpStatusCode.OK,
                "[" + string.Join(",", Invoices.Where(i => i.Value.StoreId == store).Take(1).Select(i => InvoiceJson(i.Key, i.Value))) + "]"),
            ("GET", ["api", "v1", "invoices", var id]) when Invoices.TryGetValue(id, out var invoice) => Json(HttpStatusCode.OK, InvoiceJson(id, invoice)),
            ("GET", ["api", "v1", "invoices", var id, "payment-methods"]) when Invoices.ContainsKey(id) =>
                Json(HttpStatusCode.OK, $$"""[{"activated":true,"destination":"{{Destination}}","due":"{{Due}}","amount":"{{Due}}","paymentMethodId":"BTC-CHAIN","currency":"BTC","payments":[]}]"""),
            ("POST", ["api", "v1", "invoices", var id, "status"]) when Invoices.TryGetValue(id, out var invoice) =>
                Json(HttpStatusCode.OK, InvoiceJson(id, Invoices[id] = invoice with { Status = "Invalid", AdditionalStatus = "Marked" })),
            _ => Json(HttpStatusCode.NotFound, """{"code":"not-found","message":"Not found"}"""),
        };
    }

    private HttpResponseMessage CreateInvoice(string store)
    {
        var id = "inv" + Guid.NewGuid().ToString("N")[..10];
        Invoices[id] = new Invoice(store, "New", "None", "MediumSpeed");
        return Json(HttpStatusCode.OK, InvoiceJson(id, Invoices[id]));
    }

    private static string InvoiceJson(string id, Invoice invoice) => $$"""
        {"id":"{{id}}","storeId":"{{invoice.StoreId}}","amount":"0.001","status":"{{invoice.Status}}","additionalStatus":"{{invoice.AdditionalStatus}}",
         "monitoringExpiration":1790901480,"expirationTime":1790815080,"createdTime":1790814180,"currency":"BTC",
         "checkout":{{(invoice.SpeedPolicy is null ? "{}" : $$"""{"speedPolicy":"{{invoice.SpeedPolicy}}"}""")}}}
        """;

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}

internal sealed class OptionsBox<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; set; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
