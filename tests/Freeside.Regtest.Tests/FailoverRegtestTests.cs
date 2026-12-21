using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Infrastructure.Payments;
using Freeside.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NBitcoin;
using NBitcoin.RPC;

namespace Freeside.Regtest.Tests;

/// <summary>
/// Failover end to end (#95; project.md P8): with the Strike rail forced down, sales continue on the
/// developer's xpub rail in the real regtest BTCPay, and an invoice paid there reaches Paid.
/// </summary>
[Trait("Category", "Regtest")]
public sealed class FailoverRegtestTests(RegtestStoreFixture stack) : IClassFixture<RegtestStoreFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task With_Strike_down_sales_continue_on_the_xpub_rail_and_settle()
    {
        using var host = BuildHost();
        await host.StartAsync(Ct);
        var strike = host.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single();
        strike.SetUnavailable(true);
        var developer = Guid.NewGuid().ToString("D");
        var plan = new DeveloperRailPlan(
            developer,
            [new RailChoice(RailId.Strike, "handle"), new RailChoice(RailId.BtcpayOnchain, stack.StoreId)],
            [new RailChoice(RailId.Strike, "handle")]);

        var invoices = new List<CheckoutInvoices>();
        for (var i = 0; i < 4; i++)
        {
            using var scope = host.Services.CreateScope();
            invoices.Add(await scope.ServiceProvider.GetRequiredService<CheckoutRails>().CreateAsync(
                plan, new Core.Monetary.Money(2_000, Currency.Usd), new MilliSats(30_000_000), $"order-failover-{i}", "corr-" + Guid.NewGuid().ToString("N"), Ct));
        }

        Assert.All(invoices, i => Assert.Equal(RailId.BtcpayOnchain, i.OnChain!.Ref.Rail));
        Assert.All(invoices, i => Assert.Null(i.Lightning));
        Assert.Equal(BreakerState.Open, host.Services.GetRequiredService<RailHealth>().GetState(RailId.Strike));

        var paid = invoices[^1].OnChain!;
        await stack.Bitcoind.SendToAddressAsync(
            BitcoinAddress.Create(paid.Destination, Network.RegTest),
            NBitcoin.Money.Satoshis(paid.Amount.Value / MilliSats.PerSat),
            new SendToAddressParameters { Replaceable = false },
            Ct);
        await stack.Bitcoind.GenerateAsync(1, Ct);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        PaymentDecision? decision = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = host.Services.CreateScope();
            decision = await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(paid.Ref, "test", null, Ct);
            if (decision?.Target == PaymentState.Paid)
            {
                break;
            }

            await Task.Delay(500, Ct);
        }

        Assert.Equal(PaymentState.Paid, decision?.Target);
        await host.StopAsync(Ct);
    }

    private IHost BuildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = "regtest",
            ["Database:ConnectionString"] = RegtestStack.AppDatabase,
            ["Database:Authentication"] = "Password",
            ["Auth:PublicOrigin"] = "http://localhost:5080",
            ["Auth:Passkeys:ServerDomain"] = "localhost",
            ["Email:From"] = "Freeside <no-reply@freeside.localhost>",
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = "1025",
            ["Email:Smtp:UseTls"] = "false",
            ["Btcpay:BaseUrl"] = RegtestStack.BtcpayUrl.ToString(),
            ["Btcpay:ApiKey"] = stack.RailApiKey,
            ["Btcpay:StartupCheckTimeout"] = "00:00:10",
            ["Btcpay:Stores:0:StoreId"] = stack.StoreId,
            ["Btcpay:Stores:0:WebhookSecret"] = "unused-webhook-secret-0001",
            ["Payments:Strike:Adapter"] = "Fake",
            ["WorkQueues:PollInterval"] = "00:00:00.200",
        });
        WorkerServices.Configure(builder.Services, builder.Configuration);
        return builder.Build();
    }
}
