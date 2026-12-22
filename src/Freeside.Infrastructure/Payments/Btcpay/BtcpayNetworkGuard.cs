using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using Freeside.Core.Bitcoin;
using Freeside.Core.Payments;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>
/// Checks, before the BTCPay rail is used and every <see cref="BtcpayOptions.ProbeInterval"/> after,
/// that BTCPay is synchronized, and that every configured store doesn't settle at 0-conf and pays
/// to addresses for <c>Bitcoin:Network</c> (AGENTS.md §2, invariants 3 and 4; §4.5).
/// <list type="bullet">
/// <item>A mismatch at startup refuses to start; found later, it stops the app.</item>
/// <item>Unreachable, unsynchronized or misconfigured holds the rail off and starts anyway, so the
/// other rails keep selling (project.md P8, ADR 0013). So does no <c>Btcpay:BaseUrl</c>.</item>
/// </list>
/// The addresses checked are those of each store's newest invoice. BTCPay's address preview would
/// need <c>CanModifyStoreSettings</c>, which also changes a store's xpub, and the app's key must not
/// hold it (project.md P4; AGENTS.md §4.6). Every new invoice's address is checked as well
/// (<see cref="BtcpayOnchainRail"/>), so a store with no invoices yet is still covered.
/// </summary>
internal sealed class BtcpayNetworkGuard(
    BtcpayClientFactory clients,
    IOptionsMonitor<BtcpayOptions> options,
    IOptions<BitcoinOptions> bitcoin,
    RailHealth health,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<BtcpayNetworkGuard> logger) : IHostedService, IDisposable
{
    public const string UnverifiedHold = "network-unverified";
    public const string NotConfiguredHold = "not-configured";

    // Cancelled, never disposed, as BackgroundService does: the host can dispose its services
    // before it stops them (seen with WebApplicationFactory), and StopAsync must still work then.
    // A token source without timers holds nothing that needs releasing.
    private readonly CancellationTokenSource _stopping = new();
    private Task? _probe;

    internal enum Outcome
    {
        Verified = 1,
        Unverified = 2,
        Mismatch = 3,
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.CurrentValue.IsConfigured)
        {
            health.Hold(RailId.BtcpayOnchain, NotConfiguredHold);
            return;
        }

        health.Hold(RailId.BtcpayOnchain, UnverifiedHold);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.CurrentValue.StartupCheckTimeout);
        var (outcome, detail) = await CheckAsync(timeout.Token).ConfigureAwait(false);
        if (outcome == Outcome.Mismatch)
        {
            BtcpayLog.NetworkMismatch(logger, detail);
            throw new InvalidOperationException($"BTCPay failed the network check: {detail}. Refusing to start (AGENTS.md §2, invariant 4).");
        }

        Record(outcome, detail);
        _probe = ProbeAsync(_stopping.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_probe is not null)
        {
            await _probe.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose() => _stopping.Cancel();

    internal async Task<(Outcome Outcome, string Detail)> CheckAsync(CancellationToken cancellationToken)
    {
        var network = bitcoin.Value.GetNetwork();
        var stores = options.CurrentValue.Stores;
        try
        {
            var client = clients.Create();
            var synchronized = (await client.GetHealth(cancellationToken).ConfigureAwait(false)).Synchronized;
            await RecordSyncAsync(client, synchronized, cancellationToken).ConfigureAwait(false);
            if (!synchronized)
            {
                return (Outcome.Unverified, "BTCPay isn't synchronized");
            }

            if (stores.Count == 0)
            {
                return (Outcome.Unverified, "no store is configured to check the network with (Btcpay:Stores)");
            }

            foreach (var storeId in stores.Select(s => s.StoreId!))
            {
                if ((await client.GetStore(storeId, cancellationToken).ConfigureAwait(false)).SpeedPolicy == SpeedPolicy.HighSpeed)
                {
                    return (Outcome.Mismatch, $"store {storeId} settles at 0-conf (HighSpeed), which needs an ADR (AGENTS.md §4.5)");
                }

                var newest = (await client.GetInvoices(storeId, take: 1, token: cancellationToken).ConfigureAwait(false)).FirstOrDefault();
                if (newest is null)
                {
                    continue;
                }

                var address = (await client.GetInvoicePaymentMethods(newest.Id, token: cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(m => m.PaymentMethodId == BtcpayOnchainRail.PaymentMethodId)?.Destination;
                if (address is not null && !BtcpayNetworks.IsAddressOn(address, network))
                {
                    return (Outcome.Mismatch, $"store {storeId} pays to addresses that aren't {BtcpayNetworks.AddressPrefix(network)}… addresses for {network}");
                }
            }

            return (Outcome.Verified, "");
        }
        catch (GreenfieldAPIException ex)
        {
            return (Outcome.Unverified, $"BTCPay answered HTTP {ex.HttpCode} ({ex.APIError?.Code})");
        }
        catch (HttpRequestException ex)
        {
            return (Outcome.Unverified, $"BTCPay is unreachable ({ex.HttpRequestError})");
        }
        catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
        {
            return (Outcome.Unverified, "BTCPay didn't answer in time");
        }
    }

    /// <summary>Node sync for the metrics (#121). Best effort: a failure here never changes the check.</summary>
    private static async Task RecordSyncAsync(BTCPayServerClient client, bool synchronized, CancellationToken cancellationToken)
    {
        long? syncHeight = null;
        long? chainHeight = null;
        try
        {
            var status = (await client.GetServerInfo(cancellationToken).ConfigureAwait(false)).SyncStatus?
                .OfType<ServerInfoSyncStatusData>().FirstOrDefault();
            syncHeight = status?.SyncHeight;
            chainHeight = status?.ChainHeight;
        }
        catch (Exception ex) when (ex is GreenfieldAPIException or HttpRequestException)
        {
            // Heights stay unknown; the synchronized flag from GetHealth is still recorded.
        }

        Observability.PaymentMetrics.Node(synchronized, syncHeight, chainHeight);
    }

    private void Record(Outcome outcome, string detail)
    {
        if (outcome == Outcome.Verified)
        {
            if (health.HeldBecause(RailId.BtcpayOnchain) == UnverifiedHold)
            {
                health.Release(RailId.BtcpayOnchain);
                var stores = options.CurrentValue.Stores.Count;
                var network = bitcoin.Value.GetNetwork();
                BtcpayLog.NetworkVerified(logger, stores, network);
            }
        }
        else if (health.HeldBecause(RailId.BtcpayOnchain) == UnverifiedHold)
        {
            BtcpayLog.NetworkUnverified(logger, detail, options.CurrentValue.ProbeInterval);
        }
    }

    private async Task ProbeAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.CurrentValue.ProbeInterval, time, stoppingToken).ConfigureAwait(false);
                var (outcome, detail) = await CheckAsync(stoppingToken).ConfigureAwait(false);
                if (outcome == Outcome.Mismatch)
                {
                    health.Hold(RailId.BtcpayOnchain, "network-mismatch");
                    BtcpayLog.NetworkMismatch(logger, detail);
                    lifetime.StopApplication();
                    return;
                }

                Record(outcome, detail);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
