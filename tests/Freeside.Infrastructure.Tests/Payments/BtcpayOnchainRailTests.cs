using System.Net;
using System.Text.Json.Nodes;
using Freeside.Core.Bitcoin;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using C = Freeside.Core.Payments.RailInvoiceConditions;

namespace Freeside.Infrastructure.Tests.Payments;

public sealed class BtcpayOnchainRailTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StubBtcpay _btcpay = new();
    private readonly RailHealth _health = new(TimeProvider.System, new OptionsBox<PaymentOptions>(new PaymentOptions()));

    public void Dispose() => _btcpay.Dispose();

    [Theory]
    [InlineData("New", "None", RailInvoiceState.New, C.None)]
    [InlineData("New", "PaidPartial", RailInvoiceState.New, C.PaidPartial)]
    [InlineData("Processing", "None", RailInvoiceState.Processing, C.None)]
    [InlineData("Processing", "PaidOver", RailInvoiceState.Processing, C.OverPaid)]
    [InlineData("Settled", "None", RailInvoiceState.Settled, C.None)]
    [InlineData("Settled", "PaidLate", RailInvoiceState.Settled, C.PaidLate)]
    [InlineData("Settled", "Marked", RailInvoiceState.Settled, C.ManuallyMarked)]
    [InlineData("Expired", "PaidPartial", RailInvoiceState.Expired, C.PaidPartial)]
    [InlineData("Invalid", "Marked", RailInvoiceState.Invalid, C.ManuallyMarked)]
    public async Task Maps_BTCPay_statuses(string status, string additional, RailInvoiceState state, C conditions)
    {
        _btcpay.Invoices["inv1"] = new StubBtcpay.Invoice(StubBtcpay.StoreId, status, additional, "MediumSpeed");

        var snapshot = await _btcpay.Rail(_health).GetAsync(Ref("inv1"), Ct);

        Assert.Equal((state, conditions), (snapshot.State, snapshot.Conditions));
    }

    [Theory]
    [InlineData("HighSpeed")]
    [InlineData(null)]
    public async Task A_zero_conf_or_unknown_speed_policy_violates_the_settlement_policy(string? speedPolicy)
    {
        _btcpay.Invoices["inv1"] = new StubBtcpay.Invoice(StubBtcpay.StoreId, "Settled", "None", speedPolicy);

        var snapshot = await _btcpay.Rail(_health).GetAsync(Ref("inv1"), Ct);

        Assert.True(snapshot.Has(C.SettlementPolicyViolated));
    }

    [Fact]
    public async Task An_invoice_from_another_store_is_refused()
    {
        _btcpay.Invoices["inv1"] = new StubBtcpay.Invoice("another-store", "Settled", "None", "MediumSpeed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _btcpay.Rail(_health).GetAsync(Ref("inv1"), Ct));
    }

    [Fact]
    public async Task Creates_an_on_chain_only_MediumSpeed_invoice_priced_in_BTC()
    {
        var invoice = await _btcpay.Rail(_health).CreateAsync(new PaymentRequestSpec(StubBtcpay.StoreId, "order-1", new MilliSats(100_000_000), "corr-1"), Ct);

        var (_, _, body) = Assert.Single(_btcpay.Requests, r => r.Method == HttpMethod.Post);
        var request = Json(body);
        Assert.Equal(("0.001", "BTC", "MediumSpeed"), ((string?)request["amount"], (string?)request["currency"], (string?)request["checkout"]!["speedPolicy"]));
        Assert.Equal(["BTC-CHAIN"], request["checkout"]!["paymentMethods"]!.AsArray().Select(m => (string?)m));
        Assert.Equal(("order-1", "corr-1"), ((string?)request["metadata"]!["orderId"], (string?)request["metadata"]!["freesideCorrelationId"]));
        Assert.Equal((StubBtcpay.RegtestAddress, 100_000_000L), (invoice.Destination, invoice.Amount.Value));
        Assert.Equal(StubBtcpay.StoreId, invoice.Ref.Account);
    }

    [Fact]
    public async Task An_address_for_another_network_holds_the_rail()
    {
        _btcpay.Destination = StubBtcpay.SignetAddress;

        var ex = await Assert.ThrowsAsync<RailUnavailableException>(() =>
            _btcpay.Rail(_health).CreateAsync(new PaymentRequestSpec(StubBtcpay.StoreId, "order-1", new MilliSats(100_000_000), "corr-1"), Ct));

        Assert.Contains("another network", ex.Message, StringComparison.Ordinal);
        Assert.Equal("network-mismatch", _health.HeldBecause(RailId.BtcpayOnchain));
    }

    [Fact]
    public async Task On_chain_amounts_must_be_whole_satoshis() =>
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _btcpay.Rail(_health).CreateAsync(new PaymentRequestSpec(StubBtcpay.StoreId, "order-1", new MilliSats(1_500), "corr-1"), Ct));

    [Fact]
    public async Task A_refused_API_key_opens_the_breaker_at_once()
    {
        _btcpay.FailWith = HttpStatusCode.Unauthorized;

        var ex = await Assert.ThrowsAsync<RailUnavailableException>(() => _btcpay.Rail(_health).GetAsync(Ref("inv1"), Ct));

        Assert.Equal(RailFailureKind.Authentication, ex.Kind);
        Assert.Equal(BreakerState.Open, _health.GetState(RailId.BtcpayOnchain));
    }

    [Fact]
    public async Task A_missing_store_rejects_that_developers_account()
    {
        var ex = await Assert.ThrowsAsync<RailAccountRejectedException>(() =>
            _btcpay.Rail(_health).CreateAsync(new PaymentRequestSpec("no-such-store", "order-1", new MilliSats(100_000_000), "corr-1"), Ct));

        Assert.Equal("no-such-store", ex.Account);
    }

    [Fact]
    public async Task Cancelling_marks_the_invoice_invalid()
    {
        _btcpay.Invoices["inv1"] = new StubBtcpay.Invoice(StubBtcpay.StoreId, "New", "None", "MediumSpeed");

        await _btcpay.Rail(_health).CancelAsync(Ref("inv1"), Ct);

        var (_, path, body) = Assert.Single(_btcpay.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(("/api/v1/invoices/inv1/status", "Invalid"), (path, (string?)Json(body)["status"]));
    }

    [Theory]
    [InlineData(BitcoinNetwork.Regtest, StubBtcpay.RegtestAddress, true)]
    [InlineData(BitcoinNetwork.Signet, StubBtcpay.RegtestAddress, false)]
    [InlineData(BitcoinNetwork.Signet, StubBtcpay.SignetAddress, true)]
    [InlineData(BitcoinNetwork.Mainnet, StubBtcpay.SignetAddress, false)]
    [InlineData(BitcoinNetwork.Regtest, "bcrt1-not-an-address", false)]
    [InlineData(BitcoinNetwork.Regtest, "mipcBbFg9gMiCh81Kj8tqqdgoZub1ZJRfn", false)]
    public void Addresses_must_be_bech32_on_the_configured_network(BitcoinNetwork network, string address, bool expected) =>
        Assert.Equal(expected, Infrastructure.Payments.Btcpay.BtcpayNetworks.IsAddressOn(address, network));

    private static RailInvoiceRef Ref(string invoiceId) => new(RailId.BtcpayOnchain, StubBtcpay.StoreId, invoiceId);

    // The Greenfield client writes PascalCase names; BTCPay reads them case-insensitively.
    private static JsonNode Json(string? body) =>
        JsonNode.Parse(body!, new JsonNodeOptions { PropertyNameCaseInsensitive = true })!;
}
