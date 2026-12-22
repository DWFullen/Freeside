using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Payments;
using Freeside.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NBitcoin;
using NBitcoin.RPC;

namespace Freeside.Regtest.Tests;

/// <summary>
/// The listing fee end to end (#110; project.md §4.4, §4.6): paid on-chain into the platform's own
/// regtest BTCPay store, it credits $100 to the developer's fee account and the title can be listed.
/// </summary>
[Trait("Category", "Regtest")]
public sealed class ListingFeeRegtestTests(RegtestStoreFixture stack) : IClassFixture<RegtestStoreFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Paying_the_listing_fee_on_chain_credits_the_fee_account_and_lets_the_title_list()
    {
        using var host = BuildHost();
        await host.StartAsync(Ct);
        var (developer, title) = await SeedAsync();

        using (var scope = host.Services.CreateScope())
        {
            await Assert.ThrowsAsync<ListingRefusedException>(() =>
                scope.ServiceProvider.GetRequiredService<TitleListing>().ListAsync(developer, title, "dev", "corr", ownershipAttested: true, Ct));
        }

        PlatformPaymentView view;
        using (var scope = host.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PlatformPayments>();
            var payment = await payments.StartListingFeeAsync(developer, title, "corr-" + Guid.NewGuid().ToString("N"), Ct);
            view = (await payments.ViewAsync(developer, payment.Id, Ct))!;
        }

        var onchain = view.OnChain!;
        await stack.Bitcoind.SendToAddressAsync(
            BitcoinAddress.Create(onchain.Destination, Network.RegTest),
            NBitcoin.Money.Satoshis(onchain.Amount.Value / MilliSats.PerSat),
            new SendToAddressParameters { Replaceable = false },
            Ct);
        await stack.Bitcoind.GenerateAsync(1, Ct);

        var reference = await InvoiceAsync(host, view.Payment);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = host.Services.CreateScope();
            if ((await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(reference, "test", null, Ct))?.Target == PaymentState.Paid)
            {
                break;
            }

            await Task.Delay(500, Ct);
        }

        using (var scope = host.Services.CreateScope())
        {
            var account = await scope.ServiceProvider.GetRequiredService<FeeAccounts>().GetAsync(developer, Ct);
            Assert.Equal(10_000, account.PrepaidMinor);
            Assert.Equal(TitleStatus.Listed, await scope.ServiceProvider.GetRequiredService<TitleListing>().ListAsync(developer, title, "dev", "corr", ownershipAttested: true, Ct));
        }

        await host.StopAsync(Ct);
    }

    private static async Task<RailInvoiceRef> InvoiceAsync(IHost host, PlatformPayment payment)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.FreesideDbContext>();
        var reference = payment.Ref;
        var record = await db.RailInvoices.SingleAsync(r => r.OrderRef == reference && r.Rail == RailId.BtcpayOnchain.Value, Ct);
        return new RailInvoiceRef(RailId.BtcpayOnchain, record.Account, record.ExternalId);
    }

    private static async Task<(Guid Developer, Guid Title)> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var options = new DbContextOptionsBuilder<Infrastructure.FreesideDbContext>();
        Infrastructure.FreesideDbContextOptions.Configure(options, RegtestStack.AppDatabase);
        await using var db = new Infrastructure.FreesideDbContext(options.Options);
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + suffix, "Regtest Studio", now);
        var title = new Title(Guid.NewGuid(), developer.Id, "game-" + suffix, "Regtest Game " + suffix, now);
        title.SetPrice(TitlePrice.Fixed(PriceAmount.Usd(1_500)), now);
        title.UpdateStorePage(title.Name, "A game.", "About the game.", "Any 64-bit CPU", [], now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        db.Titles.Add(title);
        db.Builds.Add(new Build(Guid.NewGuid(), title.Id, BuildOs.Linux, "1.0", Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), 10, "game.zip", now));
        await db.SaveChangesAsync(Ct);
        return (developer.Id, title.Id);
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
            ["Payments:RateAdapter"] = "Fake",
            ["Platform:Payments:OnchainStoreId"] = stack.StoreId,
            ["WorkQueues:PollInterval"] = "00:00:00.200",
        });
        WorkerServices.Configure(builder.Services, builder.Configuration);
        builder.Services.AddFreesideCheckout(builder.Configuration);
        return builder.Build();
    }
}
