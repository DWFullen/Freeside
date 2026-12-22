using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Core.Fees.Fakes;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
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
/// ACH mandates and fee debits against the fake collector (#113; project.md §4.4, D4, P7, P8):
/// cadence and threshold, 2-banking-day notice, roll-forward under $10, and every return path.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class FeeDebitsTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Tuesday 2026-12-22; Christmas Friday is a Fed holiday.
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero));
    private FakeFeeCollector _collector = null!;
    private ServiceProvider _services = null!;
    private bool _withCollector = true;

    public ValueTask InitializeAsync()
    {
        _collector = new FakeFeeCollector(_clock);
        _services = Build();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Owed_fees_over_10_dollars_are_announced_2_banking_days_ahead_then_debited_and_settled()
    {
        var developer = await SeedAsync(owed: 2_400);

        await RunAsync();
        var announced = await DebitAsync(developer);
        Assert.Equal(FeeDebitState.Announced, announced.State);
        Assert.Equal(new DateOnly(2026, 12, 24), announced.DebitOn);
        Assert.Equal(1L, await OutboxAsync(FeeDebits.AnnouncedMessageType, developer));

        _clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        Assert.Equal(FeeDebitState.Announced, (await DebitAsync(developer)).State);

        _clock.Advance(TimeSpan.FromDays(1));
        await RunAsync();
        var initiated = await DebitAsync(developer);
        Assert.Equal(FeeDebitState.Initiated, initiated.State);
        Assert.Equal(2_400, initiated.InitiatedMinor);
        Assert.Equal(0, (await AccountAsync(developer)).CollectableMinor);

        _collector.Settle(new DebitId(initiated.ProviderDebitId!));
        await RunAsync();

        Assert.Equal(FeeDebitState.Settled, (await DebitAsync(developer)).State);
        Assert.Equal(0, (await AccountAsync(developer)).OwedMinor);
    }

    [Fact]
    public async Task Under_10_dollars_rolls_forward_and_a_second_debit_waits_for_next_month()
    {
        var developer = await SeedAsync(owed: 999);
        await RunAsync();
        Assert.Null(await DebitOrNullAsync(developer));

        await AccrueAsync(developer, 1_100);
        await RunAsync();
        var first = await DebitAsync(developer);
        Assert.Equal(2_099, first.AmountMinor);
        await CompleteAsync(developer);

        await AccrueAsync(developer, 5_000);
        await RunAsync();
        Assert.Single(await DebitsAsync(developer));

        _clock.Set(new DateTimeOffset(2027, 1, 4, 15, 0, 0, TimeSpan.Zero));
        await RunAsync();
        Assert.Equal(2, (await DebitsAsync(developer)).Count);
    }

    [Fact]
    public async Task Reaching_500_dollars_announces_a_debit_at_once_even_after_this_months_debit()
    {
        var developer = await SeedAsync(owed: 1_500);
        await RunAsync();
        await CompleteAsync(developer);

        await AccrueAsync(developer, 50_000);
        await RunAsync();

        var debits = await DebitsAsync(developer);
        Assert.Equal(2, debits.Count);
        Assert.Equal(50_000, debits[^1].AmountMinor);
    }

    [Fact]
    public async Task Fees_paid_another_way_before_the_debit_date_reduce_or_cancel_it()
    {
        var developer = await SeedAsync(owed: 3_000);
        await RunAsync();
        await TopUpAsync(developer, 1_000);
        _clock.Advance(TimeSpan.FromDays(2));
        await RunAsync();
        Assert.Equal(2_000, (await DebitAsync(developer)).InitiatedMinor);

        var other = await SeedAsync(owed: 3_000);
        await RunAsync();
        await TopUpAsync(other, 3_000);
        _clock.Advance(TimeSpan.FromDays(5)); // Announced Thursday the 24th; debit on Tuesday the 29th (Christmas and a weekend in between).
        await RunAsync();
        Assert.Equal(FeeDebitState.Cancelled, (await DebitsAsync(other))[0].State);
    }

    [Theory]
    [InlineData("R01")]
    [InlineData("R09")]
    public async Task Insufficient_funds_is_re_presented_twice_and_pauses_sales_if_not_fixed_in_7_days(string code)
    {
        var developer = await SeedAsync(owed: 4_000);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await RunToInitiatedAsync(developer);
            var debit = await DebitAsync(developer);
            Assert.Equal(attempt, debit.Attempt);
            _collector.Return(new DebitId(debit.ProviderDebitId!), code);
            await RunAsync();
        }

        var all = await DebitsAsync(developer);
        Assert.Equal(3, all.Count);
        Assert.All(all, d => Assert.Equal(FeeDebitState.Returned, d.State));
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));

        _clock.Advance(TimeSpan.FromDays(8));
        await RunAsync();
        Assert.Equal(DeveloperStatus.Paused, await StatusAsync(developer));
        Assert.Contains(PauseReasons.ReturnNotFixed, await With<SalesPauses, IReadOnlySet<string>>(p => p.OpenAsync(developer, Ct)));
    }

    [Fact]
    public async Task An_insufficient_funds_return_fixed_by_a_top_up_does_not_pause()
    {
        var developer = await SeedAsync(owed: 4_000);
        await RunToInitiatedAsync(developer);
        _collector.Return(new DebitId((await DebitAsync(developer)).ProviderDebitId!), "R01");
        await RunAsync();
        await TopUpAsync(developer, 4_000);

        _clock.Advance(TimeSpan.FromDays(8));
        await RunAsync();

        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));
    }

    [Theory]
    [InlineData("R02")]
    [InlineData("R03")]
    [InlineData("R04")]
    public async Task A_closed_or_invalid_account_ends_the_mandate_without_pausing(string code)
    {
        var developer = await SeedAsync(owed: 4_000);
        await RunToInitiatedAsync(developer);
        _collector.Return(new DebitId((await DebitAsync(developer)).ProviderDebitId!), code);
        await RunAsync();

        Assert.Null(await With<FeeDebits, FeeMandate?>(d => d.ActiveMandateAsync(developer, Ct)));
        Assert.Single(await DebitsAsync(developer));
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));
        Assert.Equal(1L, await OutboxAsync(FeeDebits.ReturnedMessageType, developer));
    }

    [Theory]
    [InlineData("R10")]
    [InlineData("R11")]
    [InlineData("R29")]
    public async Task An_unauthorized_return_pauses_at_once_even_after_settlement(string code)
    {
        var developer = await SeedAsync(owed: 4_000);
        await RunToInitiatedAsync(developer);
        var debit = await DebitAsync(developer);
        _collector.Settle(new DebitId(debit.ProviderDebitId!));
        await RunAsync();
        Assert.Equal(0, (await AccountAsync(developer)).OwedMinor);

        _clock.Advance(TimeSpan.FromDays(40));
        _collector.Return(new DebitId(debit.ProviderDebitId!), code);
        await RunAsync();

        Assert.Equal(DeveloperStatus.Paused, await StatusAsync(developer));
        Assert.Equal(4_000, (await AccountAsync(developer)).OwedMinor);
        Assert.Null(await With<FeeDebits, FeeMandate?>(d => d.ActiveMandateAsync(developer, Ct)));
        Assert.Equal(1L, await OutboxAsync(SalesPauses.PausedMessageType, developer));
    }

    [Fact]
    public async Task Without_an_ach_provider_fees_accrue_and_nobody_is_debited_or_paused()
    {
        _withCollector = false;
        await _services.DisposeAsync();
        _services = Build();
        var developer = await SeedAsync(owed: 90_000);

        for (var i = 0; i < 5; i++)
        {
            await RunAsync();
            _clock.Advance(TimeSpan.FromDays(3));
        }

        Assert.Equal(FeeDebitState.Announced, (await DebitAsync(developer)).State);
        Assert.Equal(DeveloperStatus.Active, await StatusAsync(developer));
        Assert.Equal(90_000, (await AccountAsync(developer)).CollectableMinor);
    }

    [Fact]
    public async Task A_mandate_stores_a_token_and_the_authorization_record_never_bank_numbers()
    {
        var developer = await SeedAsync(owed: 0, withMandate: false);

        await Assert.ThrowsAsync<MandateRefusedException>(() => With<FeeDebits, FeeMandate>(d => d.LinkAsync(developer, "acct 123456789", DebitClass.Ccd, Guid.NewGuid(), "v1", "I authorize", "c", Ct)));
        var mandate = await With<FeeDebits, FeeMandate>(d => d.LinkAsync(developer, "tok_fake_abc", DebitClass.Web, Guid.NewGuid(), "agreement-2026-12", "I authorize Sprawl to debit…", "c", Ct));
        var replaced = await With<FeeDebits, FeeMandate>(d => d.LinkAsync(developer, "tok_fake_def", DebitClass.Ccd, Guid.NewGuid(), "agreement-2026-12", "I authorize Sprawl to debit…", "c", Ct));

        Assert.Equal(64, mandate.AuthorizationSha256.Length);
        Assert.Equal(replaced.Id, (await With<FeeDebits, FeeMandate?>(d => d.ActiveMandateAsync(developer, Ct)))!.Id);
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => PostgresFixture.ExecuteAsync(postgres.AppConnectionString,
            $"UPDATE fee_mandates SET provider_ref = '021000021 123456789' WHERE id = '{replaced.Id}'"));
        Assert.Equal(Npgsql.PostgresErrorCodes.CheckViolation, ex.SqlState);
        Assert.Equal(0L, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM fee_mandates WHERE provider_ref ~ '[0-9]{{9,}}'"));
    }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IOptionsMonitor<FeeDebitOptions>>(new OptionsBox<FeeDebitOptions>(new FeeDebitOptions()));
        if (_withCollector)
        {
            services.AddSingleton<IFeeCollector>(_collector);
        }

        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddFreesideMessaging();
        services.AddScoped<FeeAccounts>();
        services.AddScoped<SalesPauses>();
        services.AddScoped<FeeDebits>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private async Task RunAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FeeDebits>().RunOnceAsync(Ct);
    }

    private async Task RunToInitiatedAsync(Guid developer)
    {
        for (var i = 0; i < 6; i++)
        {
            await RunAsync();
            if ((await DebitsAsync(developer)).Any(d => d.State == FeeDebitState.Initiated))
            {
                return;
            }

            _clock.Advance(TimeSpan.FromDays(1));
        }

        throw new InvalidOperationException("The debit never started.");
    }

    private async Task CompleteAsync(Guid developer)
    {
        await RunToInitiatedAsync(developer);
        _collector.Settle(new DebitId((await DebitsAsync(developer)).Single(d => d.State == FeeDebitState.Initiated).ProviderDebitId!));
        await RunAsync();
    }

    private async Task<TResult> With<TService, TResult>(Func<TService, Task<TResult>> action)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task<FeeAccount> AccountAsync(Guid developer) => With<FeeAccounts, FeeAccount>(a => a.GetAsync(developer, Ct));

    private Task<bool> TopUpAsync(Guid developer, long cents) =>
        With<FeeAccounts, bool>(a => a.CreditTopUpAsync(developer, Guid.NewGuid(), new Money(cents, Currency.Usd), "test", null, "c", Ct));

    private async Task AccrueAsync(Guid developer, long cents)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await new EfLedgerWriter(db).AppendAsync(new LedgerEntry
        {
            OccurredAt = _clock.GetUtcNow(), EntryType = FeeEntries.Accrued, SubjectType = FeeEntries.Subject, SubjectId = developer.ToString("D"),
            FiatAmount = new Money(cents, Currency.Usd), Source = "test", Actor = "system", CorrelationId = "c", IdempotencyKey = FeeEntries.OrderKey(Guid.NewGuid(), "accrued"),
        }, Ct);
    }

    private async Task<FeeDebit?> DebitOrNullAsync(Guid developer)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return db.FeeDebits.Where(d => d.DeveloperId == developer).OrderByDescending(d => d.AnnouncedAt).ThenByDescending(d => d.Attempt).FirstOrDefault();
    }

    private async Task<FeeDebit> DebitAsync(Guid developer) => (await DebitOrNullAsync(developer)) ?? throw new InvalidOperationException("No debit.");

    private async Task<List<FeeDebit>> DebitsAsync(Guid developer)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return [.. db.FeeDebits.Where(d => d.DeveloperId == developer).OrderBy(d => d.AnnouncedAt).ThenBy(d => d.Attempt)];
    }

    private async Task<DeveloperStatus> StatusAsync(Guid developer)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return db.Developers.Single(d => d.Id == developer).Status;
    }

    private Task<long> OutboxAsync(string type, Guid developer) =>
        PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM outbox_messages WHERE message_type = '{type}' AND payload::text LIKE '%{developer}%'");

    private async Task<Guid> SeedAsync(long owed, bool withMandate = true)
    {
        Guid developerId;
        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            var now = DateTimeOffset.UtcNow;
            var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
            var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
            db.Users.Add(user);
            db.Developers.Add(developer);
            await db.SaveChangesAsync(Ct);
            developerId = developer.Id;
        }

        if (withMandate)
        {
            await With<FeeDebits, FeeMandate>(d => d.LinkAsync(developerId, "tok_" + Guid.NewGuid().ToString("N")[..8], DebitClass.Ccd, Guid.NewGuid(), "agreement-2026-12", "I authorize", "c", Ct));
        }

        if (owed > 0)
        {
            await AccrueAsync(developerId, owed);
        }

        return developerId;
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;

        public void Set(DateTimeOffset now) => _now = now;
    }
}
