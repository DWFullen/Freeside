using System.Diagnostics;
using System.Globalization;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>
/// A read-only check of a configured environment's BTCPay, through the Tor sidecar (#38, ADR 0013):
/// run on the worker as <c>Freeside.Worker check-btcpay</c>. It reports, and never changes anything
/// in BTCPay except redelivering one webhook delivery, which the app acknowledges and discards as a duplicate.
/// <list type="bullet">
/// <item>BTCPay is synchronized.</item>
/// <item>The server version is the one the regtest stack pins (<see cref="ExpectedServerVersion"/>).</item>
/// <item>Every configured store pays to addresses for <c>Bitcoin:Network</c> and doesn't settle at
/// 0-conf (AGENTS.md §2, invariant 4; §4.5).</item>
/// <item>A webhook redelivery reaches the app and gets a 2xx (needs the provisioning key, worker only).</item>
/// <item>Round-trip times over Tor. ADR 0013: if checkout latency is unacceptable, move to StartTunnel.</item>
/// </list>
/// The onion address is never printed.
/// </summary>
public sealed class BtcpayConnectionCheck
{
    /// <summary>The BTCPay Server version in <c>tools/regtest/compose.yml</c>. A test keeps them equal.</summary>
    public const string ExpectedServerVersion = "2.5.1";

    public const string CommandName = "check-btcpay";

    private const int _roundTrips = 5;

    private readonly BtcpayClientFactory _clients;
    private readonly BtcpayOptions _options;
    private readonly BitcoinNetwork _network;
    private readonly TimeProvider _time;

    internal BtcpayConnectionCheck(BtcpayClientFactory clients, IOptions<BtcpayOptions> options, IOptions<BitcoinOptions> bitcoin, TimeProvider time)
    {
        _clients = clients;
        _options = options.Value;
        _network = bitcoin.Value.GetNetwork();
        _time = time;
    }

    /// <summary>Runs every check and writes one line per check. Returns 0 only if none failed.</summary>
    public async Task<int> RunAsync(TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!_options.IsConfigured)
        {
            await output.WriteLineAsync("FAIL  configuration: Btcpay:BaseUrl is not set").ConfigureAwait(false);
            return 1;
        }

        var failures = 0;
        var client = _clients.Create();

        async Task Report(string name, Func<Task<(bool? Ok, string Detail)>> check)
        {
            (bool? Ok, string Detail) result;
            try
            {
                result = await check().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is GreenfieldAPIException or HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                result = (false, Describe(ex));
            }

            var label = result.Ok switch { true => "ok   ", false => "FAIL ", null => "skip " };
            if (result.Ok == false)
            {
                failures++;
            }

            await output.WriteLineAsync($"{label} {name}: {result.Detail}").ConfigureAwait(false);
        }

        await Report("round trips", async () =>
        {
            var times = new List<long>();
            for (var i = 0; i < _roundTrips; i++)
            {
                var started = _time.GetTimestamp();
                await client.GetHealth(cancellationToken).ConfigureAwait(false);
                times.Add(_time.GetElapsedTime(started).Ticks / TimeSpan.TicksPerMillisecond);
            }

            times.Sort();
            return (true, string.Create(CultureInfo.InvariantCulture, $"{_roundTrips} health calls, min {times[0]} ms, median {times[_roundTrips / 2]} ms, max {times[^1]} ms"));
        }).ConfigureAwait(false);

        await Report("synchronized", async () =>
        {
            var health = await client.GetHealth(cancellationToken).ConfigureAwait(false);
            return (health.Synchronized, health.Synchronized ? "BTCPay reports synchronized" : "BTCPay is not synchronized");
        }).ConfigureAwait(false);

        await Report("server version", async () =>
        {
            var info = await client.GetServerInfo(cancellationToken).ConfigureAwait(false);
            var matches = VersionMatches(info.Version);
            return (matches, matches
                ? $"{info.Version}, as pinned"
                : $"{info.Version}, but the regtest stack pins {ExpectedServerVersion}: re-pin tools/regtest/compose.yml (docs/runbooks/btcpay-start9-setup.md)");
        }).ConfigureAwait(false);

        foreach (var storeId in _options.Stores.Select(s => s.StoreId).OfType<string>())
        {
            await Report($"store {storeId} network", () => CheckStoreAsync(client, storeId, cancellationToken)).ConfigureAwait(false);
            await Report($"store {storeId} webhook", () => CheckWebhookAsync(storeId, cancellationToken)).ConfigureAwait(false);
        }

        if (_options.Stores.Count == 0)
        {
            await Report("stores", () => Task.FromResult<(bool?, string)>((false, "no store is configured (Btcpay:Stores)"))).ConfigureAwait(false);
        }

        await output.WriteLineAsync(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.").ConfigureAwait(false);
        return failures == 0 ? 0 : 1;
    }

    internal static bool VersionMatches(string? version) =>
        version is not null
        && (version == ExpectedServerVersion || version.StartsWith(ExpectedServerVersion + ".", StringComparison.Ordinal) || version.StartsWith(ExpectedServerVersion + "-", StringComparison.Ordinal));

    private async Task<(bool? Ok, string Detail)> CheckStoreAsync(BTCPayServerClient client, string storeId, CancellationToken cancellationToken)
    {
        var store = await client.GetStore(storeId, cancellationToken).ConfigureAwait(false);
        if (store.SpeedPolicy == SpeedPolicy.HighSpeed)
        {
            return (false, "settles at 0-conf (HighSpeed), which needs an ADR (AGENTS.md §4.5)");
        }

        var newest = (await client.GetInvoices(storeId, take: 1, token: cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (newest is null)
        {
            return (null, $"speed policy {store.SpeedPolicy}; no invoice yet to check the address prefix with (every new invoice is checked as it is created)");
        }

        var address = (await client.GetInvoicePaymentMethods(newest.Id, token: cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(m => m.PaymentMethodId == BtcpayOnchainRail.PaymentMethodId)?.Destination;
        var prefix = BtcpayNetworks.AddressPrefix(_network);
        return address is null
            ? (null, "the newest invoice has no on-chain address")
            : BtcpayNetworks.IsAddressOn(address, _network)
                ? (true, $"speed policy {store.SpeedPolicy}; addresses start {prefix} ({_network})")
                : (false, $"addresses are not {prefix}… addresses for {_network} (AGENTS.md §2, invariant 4)");
    }

    private async Task<(bool? Ok, string Detail)> CheckWebhookAsync(string storeId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ProvisioningApiKey))
        {
            return (null, "needs Btcpay:ProvisioningApiKey to redeliver a webhook (run on the worker)");
        }

        var client = _clients.CreateProvisioning();
        var path = BtcpayWebhook.RoutePathFor(storeId);
        var webhook = (await client.GetWebhooks(storeId, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(w => w.Enabled && Uri.TryCreate(w.Url, UriKind.Absolute, out var url) && url.AbsolutePath == path);
        if (webhook is null)
        {
            return (false, $"no enabled webhook points at {path}");
        }

        // Greenfield has no test-delivery endpoint, so the check redelivers the newest real
        // delivery. The app must answer 2xx; its deduplication on originalDeliveryId discards the
        // copy (AGENTS.md §4.6), so nothing changes.
        var newest = (await client.GetWebhookDeliveries(webhook.Id, cancellationToken).ConfigureAwait(false))
            .OrderByDescending(d => d.Timestamp)
            .FirstOrDefault();
        if (newest is null)
        {
            return (null, "no delivery yet to redeliver; run again after the first invoice");
        }

        var deliveryId = await client.RedeliverWebhook(webhook.Id, newest.Id, cancellationToken).ConfigureAwait(false);

        // BTCPay records the outcome once the app answers. Wait up to a minute (Tor both ways).
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromMinutes(1))
        {
            var delivery = await client.GetWebhookDelivery(webhook.Id, deliveryId, cancellationToken).ConfigureAwait(false);
            switch (delivery?.Status)
            {
                case WebhookDeliveryStatus.HttpSuccess:
                    return (true, string.Create(CultureInfo.InvariantCulture, $"a redelivery was acknowledged by the app in {stopwatch.Elapsed.Ticks / TimeSpan.TicksPerMillisecond} ms"));
                case WebhookDeliveryStatus.HttpError or WebhookDeliveryStatus.Failed:
                    return (false, $"the redelivery got {delivery.Status}: {delivery.ErrorMessage}");
                default:
                    await Task.Delay(TimeSpan.FromSeconds(2), _time, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }

        return (false, "the redelivery wasn't recorded within a minute");
    }

    // Never the URL: the onion address is a secret (ADR 0013).
    private static string Describe(Exception ex) => ex switch
    {
        GreenfieldAPIException api => $"BTCPay answered HTTP {api.HttpCode} ({api.APIError?.Code})",
        HttpRequestException http => $"BTCPay is unreachable ({http.HttpRequestError})",
        TaskCanceledException => "BTCPay didn't answer in time",
        _ => ex.Message,
    };
}
