using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Freeside.Core.Persistence;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Refunds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Refunds;

/// <summary>The refund SLA (#119): a warning 2 days before, a strike at 7 days, a pause at three strikes.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class RefundSlaTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string _address = "bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080";

    private static readonly DateTimeOffset _start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private readonly TestClock _clock = new(_start);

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
        services.AddScoped<RefundExecution>();
        services.AddScoped<RefundSla>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task The_developer_is_warned_two_days_before_and_struck_once_at_seven()
    {
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        var request = await RequestAsync(developer);

        _clock.Advance(TimeSpan.FromDays(4));
        await RunAsync();
        Assert.Equal(0, await OutboxAsync(RefundSla.WarningMessageType, request));

        _clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        await RunAsync();
        await RunAsync();
        Assert.Equal(1, await OutboxAsync(RefundSla.WarningMessageType, request));
        Assert.Equal(0, await OutboxAsync(RefundSla.StrikeMessageType, request));

        _clock.Advance(TimeSpan.FromDays(2));
        await RunAsync();
        await RunAsync();
        Assert.Equal(1, await OutboxAsync(RefundSla.StrikeMessageType, request));
        Assert.Equal(1, await With<RefundSla, int>(s => s.StrikesAsync(developer.DeveloperId, Ct)));
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var strike = db.LedgerEntries.Single(e => e.EntryType == RefundSla.StrikeEntry && e.SubjectId == developer.DeveloperId.ToString("D"));
        Assert.Equal("1", strike.NextState);
        Assert.Equal(DeveloperStatus.Active, db.Developers.Single(d => d.Id == developer.DeveloperId).Status);
    }

    [Fact]
    public async Task A_refund_sent_in_time_or_a_discretionary_one_gives_no_strike()
    {
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        var sentInTime = await RequestAsync(developer);
        await With<RefundExecution, int>(async e =>
        {
            await e.ApproveAsync(developer.AccountId, sentInTime, Ct);
            var tx = NBitcoin.Network.RegTest.CreateTransaction();
            tx.Inputs.Add(new NBitcoin.OutPoint(NBitcoin.uint256.One, 0));
            tx.Outputs.Add(new NBitcoin.TxOut(NBitcoin.Money.Satoshis(5_000), NBitcoin.BitcoinAddress.Create(_address, NBitcoin.Network.RegTest)));
            await e.RecordSentAsync(developer.AccountId, sentInTime, tx.ToHex(), null, Ct);
            return 0;
        });

        var holder = EntitlementHolder.ForAccount(Guid.NewGuid());
        for (var i = 0; i < 3; i++)
        {
            await RequestAsync(developer, holder);
        }

        var discretionary = await RequestAsync(developer, holder);
        Assert.Equal(RefundEligibility.Discretionary, await With<RefundRequests, RefundEligibility>(async _ =>
        {
            await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
            return db.RefundRequests.Single(r => r.Id == discretionary).Eligibility;
        }));

        _clock.Advance(TimeSpan.FromDays(8));
        await RunAsync();

        Assert.Equal(0, await OutboxAsync(RefundSla.StrikeMessageType, sentInTime));
        Assert.Equal(0, await OutboxAsync(RefundSla.StrikeMessageType, discretionary));
    }

    [Fact]
    public async Task Three_strikes_in_a_year_pause_sales()
    {
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        for (var i = 0; i < 3; i++)
        {
            await RequestAsync(developer);
        }

        _clock.Advance(TimeSpan.FromDays(8));
        await RunAsync();

        Assert.Equal(3, await With<RefundSla, int>(s => s.StrikesAsync(developer.DeveloperId, Ct)));
        Assert.Contains(PauseReasons.RefundStrikes, await With<SalesPauses, IReadOnlySet<string>>(p => p.OpenAsync(developer.DeveloperId, Ct)));
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        Assert.Equal(DeveloperStatus.Paused, db.Developers.Single(d => d.Id == developer.DeveloperId).Status);
    }

    private async Task<Guid> RequestAsync((Guid DeveloperId, Guid AccountId) developer, EntitlementHolder? holder = null)
    {
        holder ??= EntitlementHolder.ForAccount(Guid.NewGuid());
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _clock.GetUtcNow().AddDays(-1), developer);
        return (await With<RefundRequests, RefundRequest>(r => r.RequestAsync([holder], purchase.EntitlementId, _address, null, Ct))).Id;
    }

    private Task<(int Warned, int Struck)> RunAsync() => With<RefundSla, (int Warned, int Struck)>(s => s.RunAsync(Ct));

    private async Task<TResult> With<TService, TResult>(Func<TService, Task<TResult>> action)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task<long> OutboxAsync(string type, Guid refund) =>
        PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM outbox_messages WHERE message_type = '{type}' AND payload::text LIKE '%{refund}%'");
}
