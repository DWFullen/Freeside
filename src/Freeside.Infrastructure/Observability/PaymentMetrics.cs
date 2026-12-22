using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Freeside.Core.Payments;

namespace Freeside.Infrastructure.Observability;

/// <summary>
/// The payment-path metrics AGENTS.md §7.5 asks for (#121). Exported to Application Insights by
/// <see cref="TelemetrySetup"/>, and alerted on in Terraform (infra/modules/platform/alerts.tf).
/// Tags carry rails, states, queues and reasons only: never an invoice, store, order, address,
/// amount or host, so nothing here identifies a buyer or the BTCPay node.
/// </summary>
public static class PaymentMetrics
{
    public const string MeterName = "Freeside.Payments";

    public const string InvoicesCreatedName = "freeside.invoices.created";
    public const string InvoiceStateName = "freeside.invoices.state_changes";
    public const string PaymentToEntitlementName = "freeside.payment.to_entitlement";
    public const string WebhookRejectedName = "freeside.webhooks.rejected";
    public const string QueueLagName = "freeside.queue.lag";
    public const string QueueDeadName = "freeside.queue.dead";
    public const string BreakerOpenName = "freeside.rail.breaker.open";
    public const string BreakerOpenedName = "freeside.rail.breaker.opened";
    public const string NodeSynchronizedName = "freeside.btcpay.synchronized";
    public const string NodeSyncHeightName = "freeside.btcpay.sync_height";
    public const string NodeChainHeightName = "freeside.btcpay.chain_height";
    public const string DownloadsName = "freeside.downloads.started";
    public const string DownloadBytesName = "freeside.downloads.bytes";

    private static readonly Meter _meter = new(MeterName);
    private static readonly ConcurrentDictionary<string, int> _breakers = new(StringComparer.Ordinal);
    private static NodeSync? _node;

    private static readonly Counter<long> _created = _meter.CreateCounter<long>(
        InvoicesCreatedName, "{invoice}", "Payment requests created, per rail.");

    private static readonly Counter<long> _states = _meter.CreateCounter<long>(
        InvoiceStateName, "{invoice}", "Invoice state changes, per rail and new state (Paid, Expired, Invalid, ...).");

    private static readonly Histogram<long> _toEntitlement = _meter.CreateHistogram<long>(
        PaymentToEntitlementName, "ms", "From the platform first seeing a payment to the entitlement being granted.");

    private static readonly Counter<long> _webhookRejected = _meter.CreateCounter<long>(
        WebhookRejectedName, "{request}", "Webhook deliveries refused (bad signature, unknown store, malformed, too large).");

    private static readonly Histogram<long> _queueLag = _meter.CreateHistogram<long>(
        QueueLagName, "ms", "How long an inbox, outbox or job row waited before its first attempt.");

    private static readonly Counter<long> _queueDead = _meter.CreateCounter<long>(
        QueueDeadName, "{item}", "Queue rows that ran out of attempts.");

    private static readonly Counter<long> _breakerOpened = _meter.CreateCounter<long>(
        BreakerOpenedName, "{event}", "Rail circuit breakers opening (checkout fails over, project.md §4.2).");

    private static readonly Counter<long> _downloads = _meter.CreateCounter<long>(
        DownloadsName, "{download}", "Signed download URLs issued.");

    private static readonly Counter<long> _downloadBytes = _meter.CreateCounter<long>(
        DownloadBytesName, "By", "Size of the builds behind the download URLs issued: an upper bound on delivery egress (AGENTS.md §5.3).");

    static PaymentMetrics()
    {
        _meter.CreateObservableGauge(
            BreakerOpenName,
            () => _breakers.Select(b => new Measurement<int>(b.Value, new KeyValuePair<string, object?>("rail", b.Key))),
            "{breaker}",
            "1 while a rail's circuit breaker is open (or half-open) in this process, 0 once it closes.");
        _meter.CreateObservableGauge(
            NodeSynchronizedName,
            () => _node is { } node ? [new Measurement<int>(node.Synchronized ? 1 : 0)] : Array.Empty<Measurement<int>>(),
            "{node}",
            "1 while BTCPay reports its node synchronized.");
        _meter.CreateObservableGauge(
            NodeSyncHeightName,
            () => _node is { SyncHeight: { } height } ? [new Measurement<long>(height)] : Array.Empty<Measurement<long>>(),
            "{block}",
            "Block height BTCPay's wallet indexer has reached.");
        _meter.CreateObservableGauge(
            NodeChainHeightName,
            () => _node is { ChainHeight: { } height } ? [new Measurement<long>(height)] : Array.Empty<Measurement<long>>(),
            "{block}",
            "Chain tip height BTCPay's node reports.");
    }

    public static void InvoiceCreated(RailId rail) => _created.Add(1, Rail(rail));

    public static void InvoiceState(RailId rail, PaymentState state) =>
        _states.Add(1, Rail(rail), new KeyValuePair<string, object?>("state", state.ToString()));

    public static void PaymentToEntitlement(RailId rail, TimeSpan elapsed) =>
        _toEntitlement.Record(Math.Max(0, elapsed.Ticks / TimeSpan.TicksPerMillisecond), Rail(rail));

    /// <param name="source">The sender, such as <c>btcpay</c>.</param>
    /// <param name="reason">A short fixed code, such as <c>bad-signature</c>.</param>
    public static void WebhookRejected(string source, string reason) =>
        _webhookRejected.Add(1, new KeyValuePair<string, object?>("source", source), new KeyValuePair<string, object?>("reason", reason));

    internal static void QueueLag(string queue, long milliseconds) =>
        _queueLag.Record(Math.Max(0, milliseconds), new KeyValuePair<string, object?>("queue", queue));

    internal static void QueueDead(string queue) => _queueDead.Add(1, new KeyValuePair<string, object?>("queue", queue));

    internal static void Breaker(RailId rail, BreakerState state)
    {
        var open = state == BreakerState.Closed ? 0 : 1;
        if (_breakers.TryGetValue(rail.Value, out var was) && was == open)
        {
            return;
        }

        _breakers[rail.Value] = open;
        if (open == 1)
        {
            _breakerOpened.Add(1, Rail(rail));
        }
    }

    internal static void Node(bool synchronized, long? syncHeight, long? chainHeight) =>
        _node = new NodeSync(synchronized, syncHeight, chainHeight);

    internal static void Download(long bytes)
    {
        _downloads.Add(1);
        _downloadBytes.Add(Math.Max(0, bytes));
    }

    private static KeyValuePair<string, object?> Rail(RailId rail) => new("rail", rail.Value);

    private sealed record NodeSync(bool Synchronized, long? SyncHeight, long? ChainHeight);
}
