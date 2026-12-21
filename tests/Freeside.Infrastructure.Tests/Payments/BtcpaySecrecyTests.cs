using System.Collections.Concurrent;
using Freeside.Core.Bitcoin;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>
/// BTCPay's address is a secret (ADR 0013: anyone with the onion address reaches its login page).
/// It must not reach a log line or an exception, including .NET's own HTTP logging.
/// </summary>
public sealed class BtcpaySecrecyTests
{
    private const string _secretHost = "secret-btcpay-host-7f3a91.invalid";

    [Fact]
    public async Task An_unreachable_BTCPay_never_puts_its_host_in_logs_or_exceptions()
    {
        var logs = new ConcurrentQueue<string>();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = "regtest",
            ["Btcpay:BaseUrl"] = $"http://{_secretHost}:49392/",
            ["Btcpay:ApiKey"] = "test-key",
            ["Btcpay:Stores:0:StoreId"] = "store-1",
            ["Btcpay:Stores:0:WebhookSecret"] = BtcpayFixtures.Secret,
            ["Btcpay:StartupCheckTimeout"] = "00:00:05",
        });
        builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(new CapturingLoggerProvider(logs));
        builder.Services.AddBitcoinNetwork();
        builder.Services.AddFreesidePayments(builder.Configuration);
        builder.Services.AddFreesidePaymentRails();
        using var host = builder.Build();

        // The startup network check reaches BTCPay first, and logs that it can't.
        await host.StartAsync(TestContext.Current.CancellationToken);
        var rail = Assert.Single(host.Services.GetServices<IPaymentRail>(), r => r.Id == RailId.BtcpayOnchain);
        var ex = await Assert.ThrowsAsync<RailUnavailableException>(() =>
            rail.GetAsync(new RailInvoiceRef(RailId.BtcpayOnchain, "store-1", "inv1"), TestContext.Current.CancellationToken));
        await host.StopAsync(TestContext.Current.CancellationToken);

        Assert.NotEmpty(logs);
        Assert.DoesNotContain(logs, line => line.Contains(_secretHost, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_secretHost, ex.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, lines);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}
