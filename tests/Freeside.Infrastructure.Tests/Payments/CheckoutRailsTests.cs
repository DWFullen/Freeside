using Freeside.Core.Catalog;
using Freeside.Core.Email;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>
/// Failover at checkout (#95; project.md §4.2, P8; payments.md §8): a platform-wide outage moves
/// every developer to their backups, a rejected account moves only its developer, the rail comes
/// back after successful trials, and each switch is a ledger row with a rate-limited notice.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class CheckoutRailsTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly Money _twentyDollars = new(2_000, Currency.Usd);
    private static readonly MilliSats _amount = new(25_000_000);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new();
    private readonly PaymentOptions _options = new();
    private FakeStrikeRail _strike = null!;
    private readonly ScriptedRail _lnurl = new(RailId.LnurlVerify, RailLayer.Lightning);
    private readonly ScriptedRail _onchain = new(RailId.BtcpayOnchain, RailLayer.OnChain);
    private RailHealth _health = null!;
    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        _strike = new FakeStrikeRail(_clock);
        _health = new RailHealth(_clock, new OptionsBox<PaymentOptions>(_options));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(_health);
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<PaymentOptions>>(new OptionsBox<PaymentOptions>(_options));
        services.AddSingleton<IPaymentRail>(_strike);
        services.AddSingleton<IPaymentRail>(_lnurl);
        services.AddSingleton<IPaymentRail>(_onchain);
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped(p => new PaymentService(
            p.GetRequiredService<FreesideDbContext>(), p.GetRequiredService<IUnitOfWork>(), p.GetRequiredService<ILedgerWriter>(),
            p.GetServices<IPaymentRail>(), [], _clock, NullLogger<PaymentService>.Instance));
        services.AddFreesideMessaging();
        services.AddScoped<CheckoutRails>();
        services.AddScoped(p => new SharedRailHealth(
            p.GetRequiredService<FreesideDbContext>(), p.GetRequiredService<IUnitOfWork>(), p.GetRequiredService<ILedgerWriter>(), _clock));
        services.AddSingleton<RailHealthRecorder>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task With_every_rail_healthy_each_layer_uses_the_first_choice_and_nothing_is_recorded()
    {
        var developer = Developer();

        var invoices = await CheckoutAsync(developer);

        Assert.Equal(RailId.Strike, invoices.Lightning!.Ref.Rail);
        Assert.Equal(RailId.BtcpayOnchain, invoices.OnChain!.Ref.Rail);
        Assert.Empty(await RoutesAsync(developer));
    }

    [Fact]
    public async Task A_Strike_outage_moves_every_developer_to_their_backup_and_opens_the_breaker()
    {
        _strike.SetUnavailable(true);
        var developers = Enumerable.Range(0, 5).Select(_ => Developer()).ToList();

        foreach (var developer in developers)
        {
            var invoices = await CheckoutAsync(developer);
            Assert.Equal(RailId.LnurlVerify, invoices.Lightning!.Ref.Rail);
            Assert.NotNull(invoices.OnChain);
        }

        Assert.Equal(BreakerState.Open, _health.GetState(RailId.Strike));
        Assert.Equal(5, _lnurl.Created.Count);
        foreach (var developer in developers)
        {
            Assert.Equal(["strike -> lnurl-verify"], await RoutesAsync(developer));
        }

        // The first three checkouts tried Strike; the rest skipped it.
        Assert.Equal(["strike: unavailable", "strike: unavailable", "strike: unavailable", "strike: breaker open", "strike: breaker open"],
            await ReasonsAsync(developers));
    }

    [Fact]
    public async Task A_rejected_account_moves_only_that_developer()
    {
        var rejected = Developer();
        var other = Developer();
        _strike.RejectAccount(Handle(rejected));

        Assert.Equal(RailId.LnurlVerify, (await CheckoutAsync(rejected)).Lightning!.Ref.Rail);
        Assert.Equal(RailId.Strike, (await CheckoutAsync(other)).Lightning!.Ref.Rail);
        Assert.Equal(BreakerState.Closed, _health.GetState(RailId.Strike));
        Assert.True(_health.IsRejected(rejected, RailId.Strike));

        // Off for an hour, then tried again.
        _clock.Advance(_options.Breaker.AccountRejectionTtl);
        Assert.False(_health.IsRejected(rejected, RailId.Strike));
    }

    [Fact]
    public async Task Strike_comes_back_after_three_good_trials_and_the_developer_is_moved_back_and_told()
    {
        var developer = Developer();
        _strike.SetUnavailable(true);
        for (var i = 0; i < 3; i++)
        {
            await CheckoutAsync(developer);
        }

        _strike.SetUnavailable(false);
        Assert.Equal(RailId.LnurlVerify, (await CheckoutAsync(developer)).Lightning!.Ref.Rail);
        _clock.Advance(_options.Breaker.Cooldown);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(RailId.Strike, (await CheckoutAsync(developer)).Lightning!.Ref.Rail);
        }

        Assert.Equal(BreakerState.Closed, _health.GetState(RailId.Strike));
        Assert.Equal(["strike -> lnurl-verify", "lnurl-verify -> strike"], await RoutesAsync(developer));
        Assert.Equal(2, await NoticesAsync(developer));
    }

    [Fact]
    public async Task The_same_switch_is_notified_again_after_an_hour()
    {
        var developer = Developer();
        _strike.RejectAccount(Handle(developer));
        await CheckoutAsync(developer);
        _strike.AllowAccount(Handle(developer));
        _clock.Advance(_options.Breaker.AccountRejectionTtl + TimeSpan.FromMinutes(1));
        await CheckoutAsync(developer);
        _strike.RejectAccount(Handle(developer));
        await CheckoutAsync(developer);

        Assert.Equal(["strike -> lnurl-verify", "lnurl-verify -> strike", "strike -> lnurl-verify"], await RoutesAsync(developer));
        Assert.Equal(3, await NoticesAsync(developer));
    }

    [Fact]
    public async Task A_quick_flap_sends_one_notice_per_direction()
    {
        var developer = Developer();
        _strike.SetUnavailable(true);
        for (var i = 0; i < 3; i++)
        {
            await CheckoutAsync(developer); // Opens the breaker: strike -> lnurl-verify once.
        }

        _strike.SetUnavailable(false);
        _clock.Advance(_options.Breaker.Cooldown);
        for (var i = 0; i < 3; i++)
        {
            await CheckoutAsync(developer); // Closes it: lnurl-verify -> strike.
        }

        _strike.SetUnavailable(true);
        for (var i = 0; i < 3; i++)
        {
            await CheckoutAsync(developer); // strike -> lnurl-verify again, within the hour.
        }

        Assert.Equal(3, (await RoutesAsync(developer)).Count);
        Assert.Equal(2, await NoticesAsync(developer));
    }

    [Fact]
    public async Task With_every_rail_down_checkout_fails_cleanly_and_creates_nothing()
    {
        var developer = Developer();
        _strike.SetUnavailable(true);
        _lnurl.Fail = () => new RailAccountRejectedException(RailId.LnurlVerify, Address(developer), "provider down");
        _onchain.Fail = () => new RailUnavailableException(RailId.BtcpayOnchain, RailFailureKind.Transient, "down");

        await Assert.ThrowsAsync<NoHealthyRailException>(() => CheckoutAsync(developer, "order-" + developer));

        Assert.Equal(0L, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM rail_invoices WHERE order_ref = 'order-{developer}'"));
    }

    [Fact]
    public async Task Below_ten_dollars_only_Lightning_is_offered()
    {
        var invoices = await CheckoutAsync(Developer(), value: new Money(999, Currency.Usd));

        Assert.Null(invoices.OnChain);
        Assert.Empty(_onchain.Created);
        Assert.NotNull(invoices.Lightning);
    }

    [Fact]
    public async Task On_chain_amounts_round_up_to_whole_satoshis()
    {
        var invoices = await CheckoutAsync(Developer(), amount: new MilliSats(25_000_001));

        Assert.Equal(25_001_000, invoices.OnChain!.Amount.Value);
        Assert.Equal(25_000_001, invoices.Lightning!.Amount.Value);
    }

    [Fact]
    public async Task A_failure_that_isnt_the_rails_is_not_failed_over()
    {
        var developer = Developer();
        _strike.SetUnavailable(true);
        for (var i = 0; i < 3; i++)
        {
            await CheckoutAsync(Developer());
        }

        _lnurl.Fail = () => new InvalidOperationException("payout config signature doesn't verify");

        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync(developer));
        Assert.False(_health.IsRejected(developer, RailId.LnurlVerify));
        Assert.Equal(BreakerState.Closed, _health.GetState(RailId.LnurlVerify));
    }

    [Fact]
    public async Task A_rail_that_outlasts_the_checkout_budget_counts_as_failed_and_later_rails_are_skipped()
    {
        _options.CheckoutBudget = TimeSpan.FromMilliseconds(200);
        _strike.SetUnavailable(true);
        _onchain.Delay = TimeSpan.FromSeconds(5);

        await Assert.ThrowsAsync<NoHealthyRailException>(() => CheckoutAsync(Developer()));

        Assert.Empty(_lnurl.Created);
    }

    [Fact]
    public async Task Breaker_changes_are_written_to_the_ledger()
    {
        _strike.SetUnavailable(true);
        for (var i = 0; i < 3; i++)
        {
            await CheckoutAsync(Developer());
        }

        // Other tests in this database share the 'strike' row; start it closed.
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, "DELETE FROM rail_breakers WHERE rail = 'strike'");
        var before = await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            "SELECT count(*) FROM ledger_entries WHERE entry_type = 'rail.breaker' AND subject_id = 'strike' AND next_state = 'Open'");
        Assert.Equal(1, await _services.GetRequiredService<RailHealthRecorder>().FlushAsync(Ct));
        Assert.Equal(before + 1, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            "SELECT count(*) FROM ledger_entries WHERE entry_type = 'rail.breaker' AND subject_id = 'strike' AND next_state = 'Open'"));
    }

    [Fact]
    public async Task The_notice_is_emailed_to_the_developers_confirmed_address_only()
    {
        var (developerId, email) = await SeedDeveloperAsync(confirmed: true);
        var (unconfirmedId, _) = await SeedDeveloperAsync(confirmed: false);
        var sender = new CapturingSender();
        await using var scope = _services.CreateAsyncScope();
        var handler = new RailSwitchedEmailHandler(scope.ServiceProvider.GetRequiredService<FreesideDbContext>(), sender, NullLogger<RailSwitchedEmailHandler>.Instance);

        await handler.HandleAsync(Item(developerId), Ct);
        await handler.HandleAsync(Item(unconfirmedId), Ct);

        var sent = Assert.Single(sender.Sent);
        Assert.Equal(email, sent.To);
        Assert.Contains("your Lightning Address instead of your Strike account", sent.TextBody, StringComparison.Ordinal);
    }

    private static WorkItem Item(Guid developerId) => new(
        1, CheckoutRails.SwitchedMessageType,
        System.Text.Json.JsonSerializer.Serialize(new CheckoutRails.RailSwitched(developerId.ToString("D"), "Lightning", "strike", "lnurl-verify", DateTimeOffset.UtcNow)),
        1, "corr-1");

    private static string Developer() => Guid.NewGuid().ToString("D");

    private static string Handle(string developer) => "handle-" + developer;

    private static string Address(string developer) => $"dev-{developer[..8]}@example.test";

    private static DeveloperRailPlan Plan(string developer) => new(
        developer,
        [new RailChoice(RailId.BtcpayOnchain, "store-" + developer)],
        [new RailChoice(RailId.Strike, Handle(developer)), new RailChoice(RailId.LnurlVerify, Address(developer))]);

    private async Task<CheckoutInvoices> CheckoutAsync(string developer, string? orderRef = null, Money? value = null, MilliSats? amount = null)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CheckoutRails>().CreateAsync(
            Plan(developer), value ?? _twentyDollars, amount ?? _amount, orderRef ?? "order-1", "corr-" + Guid.NewGuid().ToString("N"), Ct);
    }

    private async Task<List<string>> RoutesAsync(string developer)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return [.. db.LedgerEntries.Where(e => e.EntryType == CheckoutRails.RouteEntryType && e.SubjectId == developer + ":Lightning")
            .OrderBy(e => e.Id).Select(e => e.PreviousState + " -> " + e.NextState)];
    }

    private async Task<List<string?>> ReasonsAsync(IEnumerable<string> developers)
    {
        var subjects = developers.Select(d => d + ":Lightning").ToList();
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return [.. db.LedgerEntries.Where(e => e.EntryType == CheckoutRails.RouteEntryType && subjects.Contains(e.SubjectId))
            .OrderBy(e => e.Id).Select(e => e.Reason)];
    }

    private Task<long> NoticesAsync(string developer) =>
        PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM outbox_messages WHERE message_type = '{CheckoutRails.SwitchedMessageType}' AND payload::text LIKE '%{developer}%'");

    private async Task<(Guid DeveloperId, string Email)> SeedDeveloperAsync(bool confirmed)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var email = $"{Guid.NewGuid():N}@example.test";
        var user = new FreesideUser
        {
            Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now,
            Email = email, NormalizedEmail = email.ToUpperInvariant(), EmailConfirmed = confirmed,
        };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);
        return (developer.Id, email);
    }

    /// <summary>Creates invoices unless told to fail or stall.</summary>
    private sealed class ScriptedRail(RailId id, RailLayer layer) : IPaymentRail
    {
        public RailId Id => id;

        public RailLayer Layer => layer;

        public Func<Exception>? Fail { get; set; }

        public TimeSpan Delay { get; set; }

        public List<PaymentRequestSpec> Created { get; } = [];

        public async Task<RailInvoice> CreateAsync(PaymentRequestSpec request, CancellationToken cancellationToken = default)
        {
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            if (Fail?.Invoke() is { } ex)
            {
                throw ex;
            }

            Created.Add(request);
            return new RailInvoice(new RailInvoiceRef(id, request.Account, Guid.NewGuid().ToString("N")), "dest", request.Amount, DateTimeOffset.UtcNow.AddMinutes(15));
        }

        public Task<RailInvoiceSnapshot> GetAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RailInvoiceSnapshot(invoice, RailInvoiceState.New, RailInvoiceConditions.None));

        public Task CancelAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class CapturingSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }
}
