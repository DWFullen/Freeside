using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Dmca;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Operations;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Refunds;
using Freeside.Infrastructure.Tests.Refunds;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static Freeside.Infrastructure.Operations.DeveloperStanding;

namespace Freeside.Infrastructure.Tests.Operations;

/// <summary>Ongoing monitoring (#81): thresholds open review items, never pauses, and owners keep their titles.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class DeveloperStandingTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string _address = "bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080";

    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));

    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IOptions<BitcoinOptions>>(Options.Create(new BitcoinOptions { Network = "regtest" }));
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddFreesideMessaging();
        services.AddScoped<FeeAccounts>();
        services.AddScoped<SalesPauses>();
        services.AddScoped<RefundRequests>();
        services.AddScoped<RefundSla>();
        services.AddScoped<DeveloperStanding>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Theory]
    [InlineData(9, 9, 0, 0, new string[0])] // too few orders to judge a rate
    [InlineData(10, 2, 0, 0, new string[0])] // 20% is the limit, not over it
    [InlineData(10, 3, 0, 0, new[] { RefundRate })]
    [InlineData(100, 0, 1, 1, new string[0])]
    [InlineData(100, 0, 2, 0, new[] { DmcaVolume })]
    [InlineData(0, 0, 0, 2, new[] { RefundSlaMisses })]
    [InlineData(20, 5, 3, 2, new[] { RefundRate, DmcaVolume, RefundSlaMisses })]
    public void Thresholds(int paid, int refunds, int notices, int strikes, string[] expected) =>
        Assert.Equal(expected, Crossed(new Measures(paid, refunds, notices, strikes)).Select(c => c.Code));

    [Fact]
    public async Task A_high_refund_rate_opens_one_item_an_operator_closes_and_sales_and_libraries_carry_on()
    {
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        var owners = new List<RefundSeed.Purchase>();
        for (var i = 0; i < 10; i++)
        {
            owners.Add(await RefundSeed.PurchaseAsync(postgres.AppConnectionString, EntitlementHolder.ForAccount(Guid.NewGuid()), _clock.GetUtcNow().AddDays(-2), developer));
        }

        for (var i = 0; i < 3; i++)
        {
            await With<RefundRequests>(r => r.RequestAsync([owners[i].Holder], owners[i].EntitlementId, _address, null, Ct));
        }

        await With<DeveloperStanding>(s => s.RunAsync(Ct));
        await With<DeveloperStanding>(s => s.RunAsync(Ct));

        Assert.Equal([$"{Flagged}:{RefundRate}"], await EntriesAsync(developer.DeveloperId));
        await using (var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString))
        {
            Assert.Equal(DeveloperStatus.Active, db.Developers.Single(d => d.Id == developer.DeveloperId).Status);
            var untouched = owners.Skip(3).Select(o => o.EntitlementId).ToList();
            Assert.All(db.Entitlements.Where(e => untouched.Contains(e.Id)).ToList(), e => Assert.Equal(EntitlementStatus.Active, e.Status));
        }

        await With<DeveloperStanding>(s => s.ClearAsync(developer.DeveloperId, RefundRate, "operator-1", "Spoke to the developer; a bad build, now fixed.", Ct));
        await With<DeveloperStanding>(s => s.RunAsync(Ct));

        // Closing gives a clean slate: the same requests don't reopen it.
        Assert.Equal([$"{Flagged}:{RefundRate}", $"{Cleared}:{RefundRate}"], await EntriesAsync(developer.DeveloperId));
        await using var check = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        Assert.Equal("operator-1", check.LedgerEntries.Single(e => e.SubjectType == SubjectType && e.SubjectId == developer.DeveloperId.ToString("D") && e.EntryType == Cleared).Actor);
    }

    [Fact]
    public async Task Two_DMCA_notices_or_two_refund_strikes_each_open_an_item()
    {
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        var purchases = new List<RefundSeed.Purchase>();
        for (var i = 0; i < 2; i++)
        {
            purchases.Add(await RefundSeed.PurchaseAsync(postgres.AppConnectionString, EntitlementHolder.ForAccount(Guid.NewGuid()), _clock.GetUtcNow().AddDays(-1), developer));
        }

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            foreach (var purchase in purchases)
            {
                db.Set<DmcaNotice>().Add(new DmcaNotice
                {
                    Id = Guid.NewGuid(), TitleId = purchase.TitleId, DeveloperId = developer.DeveloperId, Status = DmcaStatus.Received,
                    ComplainantName = "A Rightsholder", ComplainantEmail = "rights@example.com", ComplainantContact = "1 Main St",
                    Work = "Our game", Material = "The store page art", Signature = "A Rightsholder",
                    ReceivedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow(),
                });
            }

            await db.SaveChangesAsync(Ct);
        }

        foreach (var purchase in purchases)
        {
            await With<RefundRequests>(r => r.RequestAsync([purchase.Holder], purchase.EntitlementId, _address, null, Ct));
        }

        _clock.Advance(TimeSpan.FromDays(8));
        await With<RefundSla>(s => s.RunAsync(Ct));
        await With<DeveloperStanding>(s => s.RunAsync(Ct));

        Assert.Equal([$"{Flagged}:{DmcaVolume}", $"{Flagged}:{RefundSlaMisses}"], (await EntriesAsync(developer.DeveloperId)).Order());
        await using var check = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        Assert.Equal(DeveloperStatus.Active, check.Developers.Single(d => d.Id == developer.DeveloperId).Status);
    }

    private async Task<List<string>> EntriesAsync(Guid developerId)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var subject = developerId.ToString("D");
        return [.. db.LedgerEntries.Where(e => e.SubjectType == SubjectType && e.SubjectId == subject).OrderBy(e => e.Id).Select(e => e.EntryType + ":" + e.NextState)];
    }

    private async Task With<TService>(Func<TService, Task> action)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
