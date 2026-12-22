using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Freeside.Core.Messaging;
using Freeside.Infrastructure.Observability;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Freeside.Web.Tests.Payments;

/// <summary>
/// Contract tests for <c>POST /webhooks/btcpay/{storeId}</c> (AGENTS.md §2, invariant 6; §4.6; §7.2),
/// replaying webhooks captured from BTCPay 2.5.1 (tests/Fixtures/README.md).
/// </summary>
public sealed class BtcpayWebhookEndpointTests : IAsyncDisposable
{
    private const string _secret = "regtest-fixture-webhook-secret-0001";
    private const string _store = "8tey1pkxQoeLdaVs1o7eu6kW5xsaMuPUbArs9BfEChkv";
    private const string _otherStore = "other-store";

    private static readonly string _fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "btcpay-2.5.1");

    private readonly RecordingInbox _inbox = new();
    private readonly Factory _factory;
    private readonly HttpClient _client;

    public BtcpayWebhookEndpointTests()
    {
        _factory = new Factory(_inbox);
        _client = _factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Fixtures =>
        [.. Directory.EnumerateFiles(_fixtures, "*.json").Select(Path.GetFileNameWithoutExtension).Order().Cast<string>()];

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task A_signed_webhook_is_stored_in_the_inbox_and_acknowledged(string name)
    {
        var body = Body(name);

        using var response = await PostAsync(_store, body, Signature(name));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var accepted = Assert.Single(_inbox.Calls);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("btcpay", accepted.Source);
        Assert.Equal(json.RootElement.GetProperty("originalDeliveryId").GetString(), accepted.DedupeKey);
        Assert.Equal(json.RootElement.GetProperty("type").GetString(), accepted.MessageType);
        Assert.Equal(Encoding.UTF8.GetString(body), accepted.Payload);
        Assert.Equal("fixture-correlation", accepted.CorrelationId);
    }

    [Fact]
    public async Task A_body_changed_after_signing_is_rejected()
    {
        var body = Body("paid-07-InvoiceSettled");
        body[body.Length / 2] ^= 0x01;

        using var response = await PostAsync(_store, body, Signature("paid-07-InvoiceSettled"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_inbox.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256=00")]
    [InlineData("sha256=not-hex")]
    public async Task A_missing_or_wrong_signature_is_rejected(string? signature)
    {
        using var response = await PostAsync(_store, Body("paid-07-InvoiceSettled"), signature);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_inbox.Calls);
    }

    [Fact]
    public async Task A_store_with_no_configured_secret_is_rejected()
    {
        using var response = await PostAsync("unknown-store", Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_inbox.Calls);
    }

    [Fact]
    public async Task A_replayed_delivery_is_acknowledged_but_stored_once()
    {
        using var first = await PostAsync(_store, Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"));
        using var replay = await PostAsync(_store, Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first.StatusCode, replay.StatusCode));
        Assert.Equal([true, false], _inbox.Calls.Select(c => c.Stored));
    }

    [Fact]
    public async Task A_redelivery_counts_as_the_same_delivery()
    {
        using var original = await PostAsync(_store, Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"));
        using var redelivery = await PostAsync(_store, Body("paid-08-InvoiceSettled-redelivery"), Signature("paid-08-InvoiceSettled-redelivery"));

        Assert.Equal(HttpStatusCode.OK, redelivery.StatusCode);
        Assert.Single(_inbox.Calls.Select(c => c.DedupeKey).Distinct());
        Assert.Equal([true, false], _inbox.Calls.Select(c => c.Stored));
    }

    [Fact]
    public async Task A_webhook_for_another_store_than_the_route_is_rejected()
    {
        // Signed with the other store's secret, which happens to be the same here.
        using var response = await PostAsync(_otherStore, Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_inbox.Calls);
    }

    [Fact]
    public async Task A_signed_event_that_is_not_about_an_invoice_is_acknowledged_and_not_stored()
    {
        var body = Encoding.UTF8.GetBytes($$"""{"deliveryId":"d-1","type":"PayoutCreated","storeId":"{{_store}}","payoutId":"p-1"}""");

        using var response = await PostAsync(_store, body, Sign(body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(_inbox.Calls);
    }

    [Fact]
    public async Task A_BTCPay_test_delivery_is_acknowledged_and_not_stored()
    {
        var body = Encoding.UTF8.GetBytes($$"""{"deliveryId":"d-2","type":"InvoiceSettled","storeId":"{{_store}}","invoiceId":"__test__abc"}""");

        using var response = await PostAsync(_store, body, Sign(body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(_inbox.Calls);
    }

    [Fact]
    public async Task Each_rejection_is_counted_by_reason_for_the_verification_failure_alert()
    {
        var reasons = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == PaymentMetrics.MeterName && instrument.Name == PaymentMetrics.WebhookRejectedName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var source = "";
            var reason = "";
            foreach (var tag in tags)
            {
                (source, reason) = tag.Key switch
                {
                    "source" => ((string)tag.Value!, reason),
                    "reason" => (source, (string)tag.Value!),
                    _ => (source, reason),
                };
            }

            reasons.Enqueue($"{source}/{reason}");
        });
        listener.Start();

        using (await PostAsync(_store, Body("paid-07-InvoiceSettled"), "sha256=00")) { }
        using (await PostAsync("unknown-store", Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"))) { }
        var big = new byte[1_000_001];
        using (await PostAsync(_store, big, Sign(big))) { }
        using (await PostAsync(_store, Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"))) { }

        Assert.Equal(["btcpay/bad-signature", "btcpay/too-large", "btcpay/unknown-store"], reasons.Order());
    }

    [Fact]
    public async Task A_body_over_the_limit_is_refused()
    {
        var body = new byte[1_000_001];

        using var response = await PostAsync(_store, body, Sign(body));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(_inbox.Calls);
    }

    [Fact]
    public async Task When_the_inbox_cannot_store_it_BTCPay_gets_a_server_error_and_retries()
    {
        _inbox.Fail = true;

        using var response = await PostAsync(_store, Body("paid-07-InvoiceSettled"), Signature("paid-07-InvoiceSettled"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    private async Task<HttpResponseMessage> PostAsync(string store, byte[] body, string? signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/webhooks/btcpay/{store}", UriKind.Relative))
        {
            Content = new ByteArrayContent(body),
        };
        if (signature is not null)
        {
            request.Headers.TryAddWithoutValidation("BTCPay-Sig", signature);
        }

        return await _client.SendAsync(request, Ct);
    }

    private static byte[] Body(string name) => File.ReadAllBytes(Path.Combine(_fixtures, name + ".json"));

    private static string Signature(string name) => File.ReadAllText(Path.Combine(_fixtures, name + ".sig")).Trim();

    private static string Sign(byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(_secret), body));

    internal sealed record AcceptCall(string Source, string DedupeKey, string MessageType, string Payload, string? CorrelationId, bool Stored);

    /// <summary>Records calls, and reports duplicates per (source, dedupe key) like the real inbox.</summary>
    private sealed class RecordingInbox : IInbox
    {
        private readonly ConcurrentDictionary<(string, string), bool> _seen = new();

        public ConcurrentQueue<AcceptCall> Calls { get; } = new();

        public bool Fail { get; set; }

        public Task<bool> AcceptAsync(
            string source, string dedupeKey, string messageType, string payload, string? correlationId = null, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("The database is down.");
            }

            var stored = _seen.TryAdd((source, dedupeKey), true);
            Calls.Enqueue(new AcceptCall(source, dedupeKey, messageType, payload, correlationId, stored));
            return Task.FromResult(stored);
        }
    }

    // BTCPay itself is unreachable (port 1); its network check gives up within a second and holds
    // the rail off, which this endpoint doesn't need.
    private sealed class Factory(RecordingInbox inbox) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bitcoin:Network"] = "regtest",
                ["Database:ConnectionString"] = "Host=127.0.0.1;Port=1;Database=freeside;Username=freeside_app_login;Password=unused",
                ["Database:Authentication"] = "Password",
                ["Auth:PublicOrigin"] = "https://localhost",
                ["Auth:Passkeys:ServerDomain"] = "localhost",
                ["Btcpay:BaseUrl"] = "http://127.0.0.1:1/",
                ["Btcpay:ApiKey"] = "test-key",
                ["Btcpay:StartupCheckTimeout"] = "00:00:01",
                ["Btcpay:ProbeInterval"] = "01:00:00",
                ["Btcpay:Stores:0:StoreId"] = _store,
                ["Btcpay:Stores:0:WebhookSecret"] = _secret,
                ["Btcpay:Stores:1:StoreId"] = _otherStore,
                ["Btcpay:Stores:1:WebhookSecret"] = _secret,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IInbox>();
                services.AddSingleton<IInbox>(inbox);
            });
        }
    }
}
