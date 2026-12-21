using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Infrastructure;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Payouts;
using Freeside.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NBitcoin;

namespace Freeside.Regtest.Tests;

/// <summary>
/// A developer's payout key, from intake to a watch-only BTCPay store on the regtest stack (#83):
/// the worker creates the store with the provisioning key, and the rail's first invoice on it
/// pays to the first address the developer was shown.
/// </summary>
[Trait("Category", "Regtest")]
public sealed class StoreProvisioningRegtestTests(RegtestStoreFixture stack) : IClassFixture<RegtestStoreFixture>
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("84'/1'/0'", "wpkh")]
    [InlineData("86'/1'/0'", "tr")]
    public async Task A_submitted_key_gets_a_store_whose_invoices_pay_to_the_previewed_addresses(string path, string function)
    {
        var master = new ExtKey();
        var account = master.Derive(new KeyPath(path)).Neuter();
        var descriptor = $"{function}([{master.GetPublicKey().GetHDFingerPrint()}/{path.Replace('\'', 'h')}]{account.ToString(NBitcoin.Network.RegTest)}/0/*)";

        using var worker = BuildWorker();
        await worker.StartAsync(Ct);
        var developerId = await SeedDeveloperAsync(worker.Services);

        OnchainPayoutPreview preview;
        using (var scope = worker.Services.CreateScope())
        {
            preview = await scope.ServiceProvider.GetRequiredService<OnchainPayoutIntake>().SubmitAsync(developerId, descriptor, "corr-" + Guid.NewGuid().ToString("N"), Ct);
        }

        var store = await WaitForStoreAsync(worker.Services, developerId);
        Assert.Equal(preview.KeyId, store.KeyId);

        var methods = await stack.Btcpay.GetStorePaymentMethods(store.BtcpayStoreId, onlyEnabled: true, token: Ct);
        Assert.Equal(["BTC-CHAIN"], methods.Select(m => m.PaymentMethodId));

        // The rail's key, which can't change store settings, can invoice the new store.
        var rail = worker.Services.GetServices<IPaymentRail>().Single(r => r.Id == RailId.BtcpayOnchain);
        var invoice = await rail.CreateAsync(new PaymentRequestSpec(store.BtcpayStoreId, "order-provisioned", new MilliSats(10_000_000), "corr-provisioned"), Ct);
        Assert.Equal(preview.Addresses[0], invoice.Destination);

        // The stored key is encrypted at rest.
        using (var scope = worker.Services.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<FreesideDbContext>().OnchainPayoutStores.AsNoTracking().SingleAsync(s => s.DeveloperId == developerId, Ct);
            Assert.DoesNotContain(account.ToString(NBitcoin.Network.RegTest), row.DescriptorProtected, StringComparison.Ordinal);
        }

        await worker.StopAsync(Ct);
    }

    private IHost BuildWorker()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = "regtest",
            ["Database:ConnectionString"] = RegtestStack.AppDatabase,
            ["Database:Authentication"] = "Password",
            ["Email:From"] = "Freeside <no-reply@freeside.localhost>",
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = "1025",
            ["Email:Smtp:UseTls"] = "false",
            ["Btcpay:BaseUrl"] = RegtestStack.BtcpayUrl.ToString(),
            ["Btcpay:ApiKey"] = stack.RailApiKey,
            ["Btcpay:ProvisioningApiKey"] = stack.ProvisioningApiKey,
            ["Btcpay:StartupCheckTimeout"] = "00:00:10",
            ["Btcpay:Stores:0:StoreId"] = stack.StoreId,
            ["Btcpay:Stores:0:WebhookSecret"] = "unused-webhook-secret-0001",
            ["WorkQueues:PollInterval"] = "00:00:00.200",
        });
        WorkerServices.Configure(builder.Services, builder.Configuration);
        return builder.Build();
    }

    private static async Task<Guid> SeedDeveloperAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
        var now = DateTimeOffset.UtcNow;
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);
        return developer.Id;
    }

    private static async Task<OnchainPayoutStoreSummary> WaitForStoreAsync(IServiceProvider services, Guid developerId)
    {
        var deadline = DateTimeOffset.UtcNow + _timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = services.CreateScope();
            var stores = await scope.ServiceProvider.GetRequiredService<OnchainPayoutIntake>().StoresAsync(developerId, Ct);
            if (stores.Count > 0)
            {
                return Assert.Single(stores);
            }

            await Task.Delay(250, Ct);
        }

        Assert.Fail($"No store for developer {developerId} after {_timeout.TotalSeconds:0}s.");
        return null!;
    }
}
