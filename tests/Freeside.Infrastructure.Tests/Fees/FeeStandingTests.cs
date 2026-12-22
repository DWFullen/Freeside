using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Fees;

/// <summary>
/// Fee holds, the grace allowance, pool alerts and the grace pause (#112; project.md §4.4, §4.5,
/// P3, P7, P8).
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class FeeStandingTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptionsMonitor<FeeDebitOptions>>(new OptionsBox<FeeDebitOptions>(new FeeDebitOptions()));
        services.AddSingleton<IOptionsMonitor<FeePoolOptions>>(new OptionsBox<FeePoolOptions>(new FeePoolOptions()));
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddFreesideMessaging();
        services.AddScoped<FeeAccounts>();
        services.AddScoped<SalesPauses>();
        services.AddScoped<FeeDebits>();
        services.AddScoped<FeeStanding>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Theory]
    [InlineData(10_001, PoolLevel.Healthy)]
    [InlineData(5_001, PoolLevel.Healthy)]
    [InlineData(5_000, PoolLevel.Half)]
    [InlineData(2_001, PoolLevel.Half)]
    [InlineData(2_000, PoolLevel.Low)]
    [InlineData(1, PoolLevel.Low)]
    [InlineData(0, PoolLevel.Empty)]
    [InlineData(-4_000, PoolLevel.Empty)]
    public void Pool_levels_are_50_20_and_0_percent_of_the_target(long balance, PoolLevel level) =>
        Assert.Equal(level, FeeStanding.LevelOf(balance, 10_000));

    [Fact]
    public async Task Simultaneous_checkouts_cannot_overdraw_pool_plus_grace()
    {
        var developer = await SeedAsync();
        await TopUpAsync(developer, 1_000);

        // $10 pool + $50 grace = $60: room for five $12 holds, not six.
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => TryHoldAsync(developer, 1_200))));

        Assert.Equal(5, attempts.Count(ok => ok));
        var account = await AccountAsync(developer);
        Assert.Equal(6_000, account.HeldMinor);
        Assert.Equal(0, account.AvailableMinor(5_000));
    }

    [Fact]
    public async Task A_fee_that_does_not_fit_is_refused_and_one_that_does_is_held()
    {
        var developer = await SeedAsync();
        await AccrueAsync(developer, 4_000);

        Assert.False(await TryHoldAsync(developer, 1_001));
        Assert.True(await TryHoldAsync(developer, 1_000));
        Assert.False(await TryHoldAsync(developer, 1));
    }

    [Fact]
    public async Task Going_past_the_grace_allowance_without_a_mandate_pauses_and_a_top_up_resumes()
    {
        var developer = await SeedAsync();
        await AccrueAsync(developer, 4_999);
        await ReviewAsync(developer);
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));

        await AccrueAsync(developer, 1);
        await ReviewAsync(developer);
        Assert.Equal(DeveloperStatus.Paused, await StatusAsync(developer));
        Assert.Contains(PauseReasons.GraceExceeded, await OpenAsync(developer));
        Assert.Equal(1L, await OutboxAsync(SalesPauses.PausedMessageType, developer));

        await ReviewAsync(developer);
        Assert.Equal(1L, await OutboxAsync(SalesPauses.PausedMessageType, developer));

        await TopUpAsync(developer, 100);
        await ReviewAsync(developer);
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));
        Assert.Empty(await OpenAsync(developer));
    }

    [Fact]
    public async Task Linking_a_mandate_ends_a_grace_pause()
    {
        var developer = await SeedAsync();
        await AccrueAsync(developer, 9_000);
        await ReviewAsync(developer);
        Assert.Equal(DeveloperStatus.Paused, await StatusAsync(developer));

        await LinkAsync(developer);
        Assert.Equal(1L, await OutboxAsync(FeeStanding.ReviewMessageType, developer));
        await ReviewAsync(developer);
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));
    }

    [Fact]
    public async Task A_developer_with_a_mandate_is_never_paused_or_alerted_for_an_empty_pool()
    {
        var developer = await SeedAsync();
        await LinkAsync(developer);
        await AccrueAsync(developer, 90_000);

        await ReviewAsync(developer);
        Assert.True(await With<FeeStanding, bool>(s => s.HasMandateAsync(developer, Ct)));
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));
        Assert.Empty(await OpenAsync(developer));
        Assert.Equal(0L, await OutboxAsync(FeeStanding.PoolLowMessageType, developer));
    }

    [Fact]
    public async Task Pool_alerts_go_out_once_per_drop_and_again_after_a_refill()
    {
        var developer = await SeedAsync();
        await TopUpAsync(developer, 10_000);
        await ReviewAsync(developer);
        Assert.Equal(0L, await OutboxAsync(FeeStanding.PoolLowMessageType, developer));

        await AccrueAsync(developer, 5_000);
        await ReviewAsync(developer);
        await ReviewAsync(developer);
        Assert.Equal(1L, await OutboxAsync(FeeStanding.PoolLowMessageType, developer));

        await AccrueAsync(developer, 3_000);
        await ReviewAsync(developer);
        await AccrueAsync(developer, 2_000);
        await ReviewAsync(developer);
        Assert.Equal(3L, await OutboxAsync(FeeStanding.PoolLowMessageType, developer));
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));

        await TopUpAsync(developer, 10_000);
        await ReviewAsync(developer);
        Assert.Equal(3L, await OutboxAsync(FeeStanding.PoolLowMessageType, developer));

        await AccrueAsync(developer, 6_000);
        await ReviewAsync(developer);
        Assert.Equal(4L, await OutboxAsync(FeeStanding.PoolLowMessageType, developer));
    }

    [Fact]
    public async Task A_paused_developers_libraries_are_untouched_only_status_changes()
    {
        // P3: the grace pause changes only the developer's status, which gates new checkouts.
        var developer = await SeedAsync();
        await AccrueAsync(developer, 5_000);
        await ReviewAsync(developer);
        Assert.Equal(DeveloperStatus.Paused, await StatusAsync(developer));
        Assert.Equal(0L, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE subject_type = 'entitlement' AND correlation_id LIKE 'standing-%'"));
    }

    [Fact]
    public async Task The_sweep_reviews_every_open_developer()
    {
        var developer = await SeedAsync();
        await AccrueAsync(developer, 7_000);
        await using (var scope = _services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FeeStanding>().ReviewAllAsync(Ct);
        }

        Assert.Equal(DeveloperStatus.Paused, await StatusAsync(developer));
    }

    private async Task<bool> TryHoldAsync(Guid developer, long fee)
    {
        await using var scope = _services.CreateAsyncScope();
        var standing = scope.ServiceProvider.GetRequiredService<FeeStanding>();
        var ledger = scope.ServiceProvider.GetRequiredService<ILedgerWriter>();
        try
        {
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().ExecuteAsync(
                async ct =>
                {
                    await standing.RequireRoomAsync(developer, fee, ct);
                    await ledger.AppendAsync(Entry(developer, FeeEntries.Reserved, fee, "reserved"), ct);
                },
                Ct);
            return true;
        }
        catch (FeeAllowanceExceededException)
        {
            return false;
        }
    }

    private static LedgerEntry Entry(Guid developer, string type, long cents, string suffix) => new()
    {
        OccurredAt = DateTimeOffset.UtcNow, EntryType = type, SubjectType = FeeEntries.Subject, SubjectId = developer.ToString("D"),
        FiatAmount = new Money(cents, Currency.Usd), Source = "test", Actor = "system", CorrelationId = "standing-test",
        IdempotencyKey = FeeEntries.OrderKey(Guid.NewGuid(), suffix),
    };

    private async Task AccrueAsync(Guid developer, long cents)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await new EfLedgerWriter(db).AppendAsync(Entry(developer, FeeEntries.Accrued, cents, "accrued"), Ct);
    }

    private Task<bool> TopUpAsync(Guid developer, long cents) =>
        With<FeeAccounts, bool>(a => a.CreditTopUpAsync(developer, Guid.NewGuid(), new Money(cents, Currency.Usd), "test", null, "c", Ct));

    private Task<FeeMandate> LinkAsync(Guid developer) =>
        With<FeeDebits, FeeMandate>(d => d.LinkAsync(developer, "tok_" + Guid.NewGuid().ToString("N")[..8], DebitClass.Ccd, Guid.NewGuid(), "agreement-2026-12", "I authorize", "c", Ct));

    private async Task ReviewAsync(Guid developer)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FeeStanding>().ReviewAsync(developer, "standing-test", Ct);
    }

    private Task<FeeAccount> AccountAsync(Guid developer) => With<FeeAccounts, FeeAccount>(a => a.GetAsync(developer, Ct));

    private Task<IReadOnlySet<string>> OpenAsync(Guid developer) => With<SalesPauses, IReadOnlySet<string>>(p => p.OpenAsync(developer, Ct));

    private async Task<TResult> With<TService, TResult>(Func<TService, Task<TResult>> action)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private async Task<DeveloperStatus> StatusAsync(Guid developer)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return db.Developers.Single(d => d.Id == developer).Status;
    }

    private Task<long> OutboxAsync(string type, Guid developer) =>
        PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM outbox_messages WHERE message_type = '{type}' AND payload::text LIKE '%{developer}%'");

    private async Task<Guid> SeedAsync()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);
        return developer.Id;
    }
}
