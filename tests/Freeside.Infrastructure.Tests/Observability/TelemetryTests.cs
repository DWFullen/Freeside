using Freeside.Core.Payments;
using Freeside.Infrastructure.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace Freeside.Infrastructure.Tests.Observability;

/// <summary>Metrics export setup and the payment metrics' own logic (#121; AGENTS.md §7.5).</summary>
public sealed class TelemetryTests
{
    [Fact]
    public void Payment_metrics_reach_the_exporter_with_their_tags()
    {
        var exported = new List<Metric>();
        var source = "test-" + Guid.NewGuid().ToString("N")[..8];
        using var provider = new ServiceCollection()
            .AddFreesideTelemetry(new ConfigurationBuilder().Build(), "freeside-test", metrics => metrics.AddInMemoryExporter(exported))
            .BuildServiceProvider();
        var meters = provider.GetRequiredService<MeterProvider>();

        PaymentMetrics.WebhookRejected(source, "bad-signature");
        meters.ForceFlush();

        var metric = Assert.Single(exported, m => m.Name == PaymentMetrics.WebhookRejectedName);
        var tagged = new List<string>();
        foreach (ref readonly var point in metric.GetMetricPoints())
        {
            foreach (var tag in point.Tags)
            {
                tagged.Add($"{tag.Key}={tag.Value}");
            }
        }

        Assert.Contains($"source={source}", tagged);
        Assert.Contains("reason=bad-signature", tagged);
    }

    [Fact]
    public void Without_a_connection_string_nothing_is_set_up()
    {
        using var provider = new ServiceCollection()
            .AddFreesideTelemetry(new ConfigurationBuilder().Build(), "freeside-test")
            .BuildServiceProvider();

        Assert.Null(provider.GetService<MeterProvider>());
    }

    [Fact]
    public void A_connection_string_sets_up_the_Azure_Monitor_exporter()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                // A syntactically valid connection string to nowhere; nothing is sent in this test.
                [TelemetrySetup.ConnectionStringKey] = "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://example.invalid/",
                ["AZURE_CLIENT_ID"] = "00000000-0000-0000-0000-000000000000",
            })
            .Build();
        using var provider = new ServiceCollection().AddFreesideTelemetry(configuration, "freeside-test").BuildServiceProvider();

        Assert.NotNull(provider.GetService<MeterProvider>());
    }

    [Fact]
    public void HttpClient_metrics_are_never_exported_because_they_name_the_BTCPay_host()
    {
        Assert.DoesNotContain(TelemetrySetup.Meters, m => m.StartsWith("System.Net", StringComparison.Ordinal));
        Assert.Contains("Freeside.*", TelemetrySetup.Meters);
    }

    [Fact]
    public void A_breaker_counts_one_opening_and_its_gauge_follows_the_state()
    {
        var rail = new RailId("breaker-" + Guid.NewGuid().ToString("N")[..8]);
        using var metrics = new MetricCapture();

        PaymentMetrics.Breaker(rail, BreakerState.Open);
        PaymentMetrics.Breaker(rail, BreakerState.HalfOpen);
        PaymentMetrics.Breaker(rail, BreakerState.Open);
        metrics.Observe();
        var whileOpen = metrics.Of(PaymentMetrics.BreakerOpenName, ("rail", rail.Value)).Single().Value;
        PaymentMetrics.Breaker(rail, BreakerState.Closed);
        metrics.Observe();

        Assert.Single(metrics.Of(PaymentMetrics.BreakerOpenedName, ("rail", rail.Value)));
        Assert.Equal(1, whileOpen);
        Assert.Equal(0, metrics.Of(PaymentMetrics.BreakerOpenName, ("rail", rail.Value))[^1].Value);
    }
}

/// <summary>
/// The node gauge holds the last probe process-wide, so this shares a collection (and so never runs
/// at the same time) with the network guard tests, which also probe.
/// </summary>
[Collection(NodeSyncMetricTests.Collection)]
public sealed class NodeSyncMetricTests
{
    public const string Collection = "node-sync-metric";

    [Fact]
    public void Node_sync_gauges_report_the_last_probe()
    {
        using var metrics = new MetricCapture();

        PaymentMetrics.Node(synchronized: false, syncHeight: 812_000, chainHeight: 812_345);
        metrics.Observe();

        Assert.Equal(0, metrics.Of(PaymentMetrics.NodeSynchronizedName)[^1].Value);
        Assert.Equal(812_000, metrics.Of(PaymentMetrics.NodeSyncHeightName)[^1].Value);
        Assert.Equal(812_345, metrics.Of(PaymentMetrics.NodeChainHeightName)[^1].Value);
    }
}
