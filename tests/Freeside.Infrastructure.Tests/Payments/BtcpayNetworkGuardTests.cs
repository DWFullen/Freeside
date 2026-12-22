using Freeside.Core.Bitcoin;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>AGENTS.md §2, invariant 4 (network binding) and §4.5 (no 0-conf without an ADR); project.md P8.</summary>
[Collection(Observability.NodeSyncMetricTests.Collection)]
public sealed class BtcpayNetworkGuardTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StubBtcpay _btcpay = new();
    private readonly RailHealth _health = new(TimeProvider.System, new OptionsBox<PaymentOptions>(new PaymentOptions()));

    public void Dispose() => _btcpay.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_on_the_configured_network_releases_the_rail(bool hasInvoices)
    {
        // With no invoices yet there is nothing to compare; each new invoice is checked as it's created.
        if (hasInvoices)
        {
            _btcpay.Invoices["inv1"] = new StubBtcpay.Invoice(StubBtcpay.StoreId, "Settled", "None", "MediumSpeed");
        }

        using var guard = Guard(BitcoinNetwork.Regtest);

        await guard.StartAsync(Ct);

        Assert.Null(_health.HeldBecause(RailId.BtcpayOnchain));
        await guard.StopAsync(Ct);
    }

    [Fact]
    public async Task Regtest_addresses_on_a_signet_host_refuse_startup()
    {
        _btcpay.Invoices["inv1"] = new StubBtcpay.Invoice(StubBtcpay.StoreId, "Settled", "None", "MediumSpeed");
        using var guard = Guard(BitcoinNetwork.Signet);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => guard.StartAsync(Ct));

        Assert.Contains("tb1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("invariant 4", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_store_that_settles_at_zero_conf_refuses_startup()
    {
        _btcpay.StoreSpeedPolicy = "HighSpeed";
        using var guard = Guard(BitcoinNetwork.Regtest);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => guard.StartAsync(Ct));

        Assert.Contains("HighSpeed", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unsynchronized")]
    [InlineData("unauthorized")]
    [InlineData("no stores")]
    public async Task When_the_check_cannot_finish_the_host_starts_with_the_rail_held(string problem)
    {
        var options = StubBtcpay.Options();
        switch (problem)
        {
            case "unsynchronized":
                _btcpay.Synchronized = false;
                break;
            case "unauthorized":
                _btcpay.FailWith = System.Net.HttpStatusCode.Unauthorized;
                break;
            default:
                options.Stores.Clear();
                break;
        }

        using var guard = Guard(BitcoinNetwork.Regtest, options);
        await guard.StartAsync(Ct);

        Assert.Equal(BtcpayNetworkGuard.UnverifiedHold, _health.HeldBecause(RailId.BtcpayOnchain));
        Assert.False(_health.IsAvailable(RailId.BtcpayOnchain));
        await guard.StopAsync(Ct);
    }

    /// <summary>WebApplicationFactory can dispose the host's services before it stops them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_after_being_disposed_still_works(bool configured)
    {
        var guard = Guard(BitcoinNetwork.Regtest, configured ? null : new BtcpayOptions());
        await guard.StartAsync(Ct);

        guard.Dispose();

        await guard.StopAsync(Ct);
    }

    [Fact]
    public async Task Without_a_base_URL_the_rail_is_held_and_nothing_is_called()
    {
        using var guard = Guard(BitcoinNetwork.Mainnet, new BtcpayOptions());

        await guard.StartAsync(Ct);

        Assert.Equal(BtcpayNetworkGuard.NotConfiguredHold, _health.HeldBecause(RailId.BtcpayOnchain));
        Assert.Empty(_btcpay.Requests);
        await guard.StopAsync(Ct);
    }

    [Fact]
    public async Task An_unreachable_BTCPay_starts_with_the_rail_held()
    {
        var options = StubBtcpay.Options();
        options.BaseUrl = "http://127.0.0.1:1/";
        var clients = new BtcpayClientFactory(new RealClients(), new OptionsBox<BtcpayOptions>(options));
        using var guard = new BtcpayNetworkGuard(
            clients, new OptionsBox<BtcpayOptions>(options), StubBtcpay.Bitcoin(BitcoinNetwork.Regtest), _health,
            new Lifetime(), TimeProvider.System, NullLogger<BtcpayNetworkGuard>.Instance);

        await guard.StartAsync(Ct);

        Assert.Equal(BtcpayNetworkGuard.UnverifiedHold, _health.HeldBecause(RailId.BtcpayOnchain));
        await guard.StopAsync(Ct);
    }

    private BtcpayNetworkGuard Guard(BitcoinNetwork network, BtcpayOptions? options = null)
    {
        options ??= StubBtcpay.Options();
        return new BtcpayNetworkGuard(
            _btcpay.Clients(options), new OptionsBox<BtcpayOptions>(options), StubBtcpay.Bitcoin(network), _health,
            new Lifetime(), TimeProvider.System, NullLogger<BtcpayNetworkGuard>.Instance);
    }

    private sealed class RealClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
