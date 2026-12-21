using System.Text;
using System.Text.Json;
using BTCPayServer.Client.Models;
using NBitcoin;
using NBitcoin.RPC;

namespace Freeside.Regtest.Tests;

/// <summary>
/// Records real BTCPay webhooks into <c>tests/Fixtures/btcpay-2.5.1/</c> for the contract tests.
/// Run by hand after a BTCPay upgrade: <c>make regtest-capture-fixtures</c>. Everything it records
/// is regtest-only: a throwaway store, throwaway xpub and the throwaway secret below.
/// </summary>
[Trait("Category", "Regtest")]
[Trait("Category", "FixtureCapture")]
public sealed class BtcpayFixtureCapture(RegtestStoreFixture stack) : IClassFixture<RegtestStoreFixture>
{
    public const string FixtureSecret = "regtest-fixture-webhook-secret-0001";

    private static readonly TimeSpan _eventTimeout = TimeSpan.FromSeconds(150);

    [Fact]
    public async Task Capture_webhook_fixtures()
    {
        if (Environment.GetEnvironmentVariable("FREESIDE_CAPTURE_FIXTURES") != "1")
        {
            Assert.Skip("Set FREESIDE_CAPTURE_FIXTURES=1 (make regtest-capture-fixtures) to record fixtures.");
        }

        var ct = TestContext.Current.CancellationToken;
        await using var listener = await WebhookListener.StartAsync();
        var webhook = await stack.Btcpay.CreateWebhook(
            stack.StoreId,
            new CreateStoreWebhookRequest
            {
                Url = listener.UrlForBtcpay("capture"),
                Secret = FixtureSecret,
                Enabled = true,
                AutomaticRedelivery = false,
                AuthorizedEvents = new StoreWebhookBaseData.AuthorizedEventsData { Everything = true },
            },
            ct);

        // 1. Paid in two parts, then confirmed: received (partial), received, processing, settled.
        var paid = await CreateInvoiceAsync(Money.Satoshis(100_000), expiration: null, ct);
        await PayAsync(paid.Destination, Money.Satoshis(40_000), ct);
        await WaitForAsync(listener, paid.Id, "InvoiceReceivedPayment", 1, ct);

        // What's left now includes a network fee (BTCPay's default MultiplePaymentsOnly fee mode).
        var remaining = Money.Coins((await stack.GetOnChainPaymentMethodAsync(paid.Id, ct)).Due);
        await PayAsync(paid.Destination, remaining, ct);
        await WaitForAsync(listener, paid.Id, "InvoiceProcessing", 1, ct);
        await stack.Bitcoind.GenerateAsync(1, ct);
        var settled = await WaitForAsync(listener, paid.Id, "InvoiceSettled", 1, ct);

        // 2. Marked invalid by hand (what our cancel does).
        var invalid = await CreateInvoiceAsync(Money.Satoshis(50_000), expiration: null, ct);
        await stack.Btcpay.MarkInvoiceStatus(invalid.Id, new MarkInvoiceStatusRequest { Status = InvoiceStatus.Invalid }, ct);
        await WaitForAsync(listener, invalid.Id, "InvoiceInvalid", 1, ct);

        // 3. Partly paid, then expired.
        var expired = await CreateInvoiceAsync(Money.Satoshis(50_000), TimeSpan.FromMinutes(1), ct);
        await PayAsync(expired.Destination, Money.Satoshis(10_000), ct);
        await WaitForAsync(listener, expired.Id, "InvoiceExpired", 1, ct);

        // 4. A redelivery of the settled event: new deliveryId, same originalDeliveryId.
        await stack.Btcpay.RedeliverWebhook(webhook.Id, DeliveryId(settled), ct);
        await WaitForAsync(listener, paid.Id, "InvoiceSettled", 2, ct);

        Write(listener, (paid.Id, "paid"), (invalid.Id, "invalid"), (expired.Id, "expired"));
    }

    private async Task<(string Id, string Destination)> CreateInvoiceAsync(Money amount, TimeSpan? expiration, CancellationToken ct)
    {
        var invoice = await stack.Btcpay.CreateInvoice(
            stack.StoreId,
            new CreateInvoiceRequest
            {
                Amount = amount.ToDecimal(MoneyUnit.BTC),
                Currency = "BTC",
                Metadata = new Newtonsoft.Json.Linq.JObject { ["orderId"] = "fixture-order", ["freesideCorrelationId"] = "fixture-correlation" },
                Checkout = new InvoiceDataBase.CheckoutOptions
                {
                    PaymentMethods = [RegtestStack.OnChainPaymentMethod],
                    SpeedPolicy = SpeedPolicy.MediumSpeed,
                    Expiration = expiration,
                },
            },
            ct);
        return (invoice.Id, (await stack.GetOnChainPaymentMethodAsync(invoice.Id, ct)).Destination);
    }

    private Task<uint256> PayAsync(string destination, Money amount, CancellationToken ct) =>
        stack.Bitcoind.SendToAddressAsync(
            BitcoinAddress.Create(destination, Network.RegTest), amount, new SendToAddressParameters { Replaceable = false }, ct);

    private static async Task<CapturedWebhook> WaitForAsync(WebhookListener listener, string invoiceId, string type, int count, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + _eventTimeout;
        while (true)
        {
            var matches = listener.Received.Where(w => Field(w, "invoiceId") == invoiceId && Field(w, "type") == type).ToList();
            if (matches.Count >= count)
            {
                return matches[count - 1];
            }

            Assert.True(DateTimeOffset.UtcNow < deadline, $"No {type} webhook #{count} for invoice {invoiceId}.");
            await Task.Delay(500, ct);
        }
    }

    private static void Write(WebhookListener listener, params (string InvoiceId, string Scenario)[] scenarios)
    {
        var directory = Path.Combine(RepoRoot(), "tests", "Fixtures", "btcpay-2.5.1");
        Directory.CreateDirectory(directory);
        foreach (var old in Directory.EnumerateFiles(directory, "*.json").Concat(Directory.EnumerateFiles(directory, "*.sig")))
        {
            File.Delete(old);
        }

        foreach (var (invoiceId, scenario) in scenarios)
        {
            var events = listener.Received.Where(w => Field(w, "invoiceId") == invoiceId).ToList();
            for (var i = 0; i < events.Count; i++)
            {
                var redelivery = Field(events[i], "isRedelivery") == "True" ? "-redelivery" : "";
                var name = $"{scenario}-{i + 1:00}-{Field(events[i], "type")}{redelivery}";
                File.WriteAllBytes(Path.Combine(directory, name + ".json"), events[i].Body);
                File.WriteAllText(Path.Combine(directory, name + ".sig"), events[i].Signature + "\n", Encoding.ASCII);
            }
        }
    }

    private static string DeliveryId(CapturedWebhook webhook) => Field(webhook, "deliveryId")!;

    private static string? Field(CapturedWebhook webhook, string name)
    {
        using var document = JsonDocument.Parse(webhook.Body);
        return document.RootElement.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.True => "True",
                JsonValueKind.False => "False",
                _ => value.ToString(),
            }
            : null;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Freeside.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run from inside the repository.");
    }
}
