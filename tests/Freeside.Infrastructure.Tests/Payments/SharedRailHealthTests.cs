using Freeside.Core.Ledger;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>
/// Two processes (two <see cref="RailHealth"/>s, each with its own recorder) sharing breakers and
/// rejections through Postgres (#137). Each test uses its own rail, so tests sharing the database
/// don't see each other's breakers.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class SharedRailHealthTests(PostgresFixture postgres) : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private readonly PaymentOptions _options = new();
    private readonly List<ServiceProvider> _providers = [];
    private readonly RailId _rail = new($"test-{Guid.NewGuid():N}"[..20]);

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }
    }

    private (RailHealth Health, RailHealthRecorder Recorder) Process()
    {
        var health = new RailHealth(_clock, new OptionsBox<PaymentOptions>(_options));
        var services = new ServiceCollection();
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped(p => new SharedRailHealth(
            p.GetRequiredService<FreesideDbContext>(), p.GetRequiredService<IUnitOfWork>(), p.GetRequiredService<ILedgerWriter>(), _clock));
        var provider = services.BuildServiceProvider(validateScopes: true);
        _providers.Add(provider);
        return (health, new RailHealthRecorder(health, provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<RailHealthRecorder>.Instance));
    }

    private void Fail(RailHealth health)
    {
        for (var i = 0; i < _options.Breaker.FailureThreshold; i++)
        {
            Assert.True(health.TryAcquire(_rail));
            health.RecordFailure(_rail, RailFailureKind.Transient);
        }
    }

    private void Succeed(RailHealth health)
    {
        for (var i = 0; i < _options.Breaker.SuccessThreshold; i++)
        {
            Assert.True(health.TryAcquire(_rail));
            health.RecordSuccess(_rail);
        }
    }

    private Task<long> LedgerRowsAsync(string nextState) => PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
        $"SELECT count(*) FROM ledger_entries WHERE entry_type = 'rail.breaker' AND subject_id = '{_rail.Value}' AND next_state = '{nextState}'");

    [Fact]
    public async Task A_breaker_one_process_opens_is_open_in_the_other_and_recorded_once()
    {
        var (a, recorderA) = Process();
        var (b, recorderB) = Process();

        Fail(a);
        Assert.Equal(1, await recorderA.FlushAsync(Ct));
        Assert.Equal(BreakerState.Closed, b.GetState(_rail));
        Assert.Equal(0, await recorderB.FlushAsync(Ct));

        Assert.Equal(BreakerState.Open, b.GetState(_rail));
        Assert.False(b.TryAcquire(_rail));
        Assert.Equal(1, await LedgerRowsAsync("Open"));
    }

    [Fact]
    public async Task Two_processes_opening_at_once_make_one_switch()
    {
        var (a, recorderA) = Process();
        var (b, recorderB) = Process();

        Fail(a);
        Fail(b);
        var switched = await Task.WhenAll(recorderA.FlushAsync(Ct), recorderB.FlushAsync(Ct));

        Assert.Equal(1, switched.Sum());
        Assert.Equal(1, await LedgerRowsAsync("Open"));
        Assert.Equal(BreakerState.Open, a.GetState(_rail));
        Assert.Equal(BreakerState.Open, b.GetState(_rail));
    }

    [Fact]
    public async Task Successful_trials_in_one_process_close_the_breaker_everywhere()
    {
        var (a, recorderA) = Process();
        var (b, recorderB) = Process();
        Fail(a);
        await recorderA.FlushAsync(Ct);
        await recorderB.FlushAsync(Ct);

        _clock.Advance(_options.Breaker.Cooldown);
        Assert.Equal(BreakerState.HalfOpen, a.GetState(_rail));
        Succeed(a);
        Assert.Equal(1, await recorderA.FlushAsync(Ct));
        await recorderB.FlushAsync(Ct);

        Assert.Equal(BreakerState.Closed, b.GetState(_rail));
        Assert.Equal(1, await LedgerRowsAsync("Closed"));
    }

    [Fact]
    public async Task A_process_that_missed_a_reopening_cannot_close_the_breaker()
    {
        var (a, recorderA) = Process();
        var (b, recorderB) = Process();
        Fail(a);
        await recorderA.FlushAsync(Ct);
        await recorderB.FlushAsync(Ct);
        _clock.Advance(_options.Breaker.Cooldown);

        // A's trial fails and reopens it; B, not yet synced, sees its own trials succeed.
        Assert.True(a.TryAcquire(_rail));
        a.RecordFailure(_rail, RailFailureKind.Transient);
        Assert.Equal(1, await recorderA.FlushAsync(Ct));
        Succeed(b);
        Assert.Equal(BreakerState.Closed, b.GetState(_rail));

        Assert.Equal(0, await recorderB.FlushAsync(Ct));
        Assert.Equal(BreakerState.Open, b.GetState(_rail));
        Assert.Equal(0, await LedgerRowsAsync("Closed"));
        Assert.Equal(2, await LedgerRowsAsync("Open"));
    }

    [Fact]
    public async Task A_restarted_process_starts_from_the_shared_state_with_the_same_cooldown()
    {
        var (a, recorderA) = Process();
        Fail(a);
        await recorderA.FlushAsync(Ct);
        _clock.Advance(_options.Breaker.Cooldown);
        Assert.True(a.TryAcquire(_rail));
        a.RecordFailure(_rail, RailFailureKind.Transient);
        await recorderA.FlushAsync(Ct);

        var (restarted, recorder) = Process();
        Assert.Equal(BreakerState.Closed, restarted.GetState(_rail));
        await recorder.FlushAsync(Ct);

        Assert.Equal(BreakerState.Open, restarted.GetState(_rail));
        Assert.Equal(a.CooldownOf(_rail), restarted.CooldownOf(_rail));
        Assert.Equal(_options.Breaker.Cooldown * 2, restarted.CooldownOf(_rail));
    }

    [Fact]
    public async Task A_rejected_account_is_rejected_in_every_process_until_it_expires()
    {
        var (a, recorderA) = Process();
        var (b, recorderB) = Process();
        var developer = Guid.NewGuid().ToString("D");

        a.RejectAccount(developer, _rail);
        await recorderA.FlushAsync(Ct);
        await recorderB.FlushAsync(Ct);
        Assert.True(b.IsRejected(developer, _rail));
        Assert.False(b.IsRejected(Guid.NewGuid().ToString("D"), _rail));

        _clock.Advance(_options.Breaker.AccountRejectionTtl);
        var (later, recorder) = Process();
        await recorder.FlushAsync(Ct);
        Assert.False(later.IsRejected(developer, _rail));
        Assert.False(b.IsRejected(developer, _rail));
    }
}
