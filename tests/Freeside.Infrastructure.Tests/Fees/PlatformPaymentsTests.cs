using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Orders;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeside.Infrastructure.Tests.Fees;

/// <summary>
/// Developers paying the platform (#110 listing fee, #111 top-ups; project.md §4.4, §4.6, P1, P2):
/// requests go to the platform's own store and Strike account, settlement credits the fee account
/// once, and a title can be listed only after its fee is paid.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class PlatformPaymentsTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string _platformStore = "platform-store";
    private const string _platformStrike = "freeside";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new();
    private readonly PlatformPaymentOptions _platform = new() { OnchainStoreId = _platformStore, StrikeAccount = _platformStrike };
    private FakeStrikeRail _strike = null!;
    private OnchainRail _onchain = null!;
    private FakeRateSource _rate = null!;
    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        _strike = new FakeStrikeRail(_clock);
        _onchain = new OnchainRail(_clock);
        _rate = new FakeRateSource(_clock);
        var options = new PaymentOptions();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(new RailHealth(_clock, new OptionsBox<PaymentOptions>(options)));
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<PaymentOptions>>(new OptionsBox<PaymentOptions>(options));
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<PlatformPaymentOptions>>(new OptionsBox<PlatformPaymentOptions>(_platform));
        services.AddSingleton<IRateSource>(_rate);
        services.AddSingleton<IPaymentRail>(_strike);
        services.AddSingleton<IPaymentRail>(_onchain);
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<PlatformPaymentObserver>();
        services.AddScoped(p => new PaymentService(
            p.GetRequiredService<FreesideDbContext>(), p.GetRequiredService<IUnitOfWork>(), p.GetRequiredService<ILedgerWriter>(),
            p.GetServices<IPaymentRail>(), [p.GetRequiredService<PlatformPaymentObserver>()], _clock, NullLogger<PaymentService>.Instance));
        services.AddFreesideMessaging();
        services.AddScoped<CheckoutRails>();
        services.AddScoped<FeeAccounts>();
        services.AddScoped<PlatformPayments>();
        services.AddScoped<TitleListing>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task An_unpaid_listing_fee_blocks_listing()
    {
        var (developer, title) = await SeedAsync();

        await Assert.ThrowsAsync<ListingRefusedException>(() => With<TitleListing, TitleStatus>(l => l.ListAsync(developer, title, "dev", "corr", Ct)));
        Assert.Equal(TitleStatus.Draft, await StatusAsync(title));
    }

    [Fact]
    public async Task Paying_the_listing_fee_credits_100_dollars_and_the_title_can_then_be_listed()
    {
        var (developer, title) = await SeedAsync();

        var payment = await With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-fee", Ct));
        var view = await With<PlatformPayments, PlatformPaymentView?>(p => p.ViewAsync(developer, payment.Id, Ct));

        // $100 at the fake $100,000/BTC: 100,000 sats, into the platform's own accounts only (P1).
        Assert.Equal(100_000_000, payment.AmountMsat);
        Assert.NotNull(view!.OnChain);
        Assert.NotNull(view.Lightning);
        Assert.Equal(_platformStore, Assert.Single(_onchain.Created).Account);
        var lightning = await InvoiceAsync(payment, RailId.Strike);
        Assert.Equal(_platformStrike, lightning.Account);

        _strike.Settle(lightning);
        await RefreshAsync(lightning);

        Assert.Equal(PlatformPaymentState.Paid, (await PaymentAsync(payment.Id)).State);
        Assert.Equal(10_000, (await With<FeeAccounts, FeeAccount>(a => a.GetAsync(developer, Ct))).PrepaidMinor);
        Assert.Equal(TitleStatus.Listed, await With<TitleListing, TitleStatus>(l => l.ListAsync(developer, title, "dev", "corr", Ct)));
        await Assert.ThrowsAsync<PlatformPaymentRefusedException>(() => With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-again", Ct)));
    }

    [Fact]
    public async Task An_open_request_is_reused_instead_of_making_new_addresses()
    {
        var (developer, title) = await SeedAsync();

        var first = await With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-1", Ct));
        var second = await With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-2", Ct));

        Assert.Equal(first.Id, second.Id);
        Assert.Single(_onchain.Created);
    }

    [Fact]
    public async Task Paying_both_requests_credits_once_and_sends_the_second_payment_to_review()
    {
        var (developer, title) = await SeedAsync();
        var payment = await With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-fee", Ct));
        var lightning = await InvoiceAsync(payment, RailId.Strike);
        var onchain = await InvoiceAsync(payment, RailId.BtcpayOnchain);

        _strike.Settle(lightning);
        await RefreshAsync(lightning);
        _onchain.Set(onchain, RailInvoiceState.Settled);
        await RefreshAsync(onchain);

        var stored = await PaymentAsync(payment.Id);
        Assert.Equal(PlatformPaymentState.Review, stored.State);
        Assert.Contains("second payment", stored.ReviewReason, StringComparison.Ordinal);
        Assert.Equal(10_000, (await With<FeeAccounts, FeeAccount>(a => a.GetAsync(developer, Ct))).PrepaidMinor);
    }

    [Fact]
    public async Task A_request_closes_when_every_invoice_expires_and_a_late_payment_still_counts()
    {
        var (developer, title) = await SeedAsync();
        var payment = await With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-fee", Ct));
        var lightning = await InvoiceAsync(payment, RailId.Strike);
        var onchain = await InvoiceAsync(payment, RailId.BtcpayOnchain);

        _clock.Advance(TimeSpan.FromMinutes(20));
        _onchain.Set(onchain, RailInvoiceState.Expired);
        await RefreshAsync(lightning);
        Assert.Equal(PlatformPaymentState.AwaitingPayment, (await PaymentAsync(payment.Id)).State);
        await RefreshAsync(onchain);
        Assert.Equal(PlatformPaymentState.Closed, (await PaymentAsync(payment.Id)).State);

        _onchain.Set(onchain, RailInvoiceState.Settled, RailInvoiceConditions.PaidLate);
        await RefreshAsync(onchain);

        Assert.Equal(PlatformPaymentState.Paid, (await PaymentAsync(payment.Id)).State);
        Assert.Equal(10_000, (await With<FeeAccounts, FeeAccount>(a => a.GetAsync(developer, Ct))).PrepaidMinor);
    }

    [Fact]
    public async Task A_reversal_after_the_credit_goes_to_review_and_is_not_taken_back_automatically()
    {
        var (developer, title) = await SeedAsync();
        var payment = await With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-fee", Ct));
        var onchain = await InvoiceAsync(payment, RailId.BtcpayOnchain);
        _onchain.Set(onchain, RailInvoiceState.Settled);
        await RefreshAsync(onchain);

        _onchain.Set(onchain, RailInvoiceState.Invalid);
        await RefreshAsync(onchain);

        Assert.Equal(PlatformPaymentState.Review, (await PaymentAsync(payment.Id)).State);
        Assert.Equal(10_000, (await With<FeeAccounts, FeeAccount>(a => a.GetAsync(developer, Ct))).PrepaidMinor);
    }

    [Fact]
    public async Task Someone_elses_title_unconfigured_payments_or_a_dead_rate_source_are_refused()
    {
        var (developer, title) = await SeedAsync();
        var (other, _) = await SeedAsync();

        await Assert.ThrowsAsync<PlatformPaymentRefusedException>(() => With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(other, title, "c", Ct)));
        _rate.Rate = null;
        await Assert.ThrowsAsync<PlatformPaymentRefusedException>(() => With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "c", Ct)));
        _rate.Rate = "100000";
        _platform.OnchainStoreId = null;
        _platform.StrikeAccount = null;
        await Assert.ThrowsAsync<PlatformPaymentRefusedException>(() => With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "c", Ct)));
        Assert.Empty(_onchain.Created);
    }

    [Fact]
    public async Task An_adult_title_goes_to_the_holding_queue_once_its_fee_is_paid()
    {
        var (developer, title) = await SeedAsync(ContentClassification.Adult);
        var payment = await With<PlatformPayments, PlatformPayment>(p => p.StartListingFeeAsync(developer, title, "corr-fee", Ct));
        var lightning = await InvoiceAsync(payment, RailId.Strike);
        _strike.Settle(lightning);
        await RefreshAsync(lightning);

        Assert.Equal(TitleStatus.Held, await With<TitleListing, TitleStatus>(l => l.ListAsync(developer, title, "dev", "corr", Ct)));
    }

    private async Task<TResult> With<TService, TResult>(Func<TService, Task<TResult>> action)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private async Task RefreshAsync(RailInvoiceRef invoice)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(invoice, "test", null, Ct);
    }

    private async Task<RailInvoiceRef> InvoiceAsync(PlatformPayment payment, RailId rail)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var record = db.RailInvoices.Single(r => r.OrderRef == payment.Ref && r.Rail == rail.Value);
        return new RailInvoiceRef(rail, record.Account, record.ExternalId);
    }

    private async Task<PlatformPayment> PaymentAsync(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return db.PlatformPayments.Single(p => p.Id == id);
    }

    private async Task<TitleStatus> StatusAsync(Guid title)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        return db.Titles.Single(t => t.Id == title).Status;
    }

    private async Task<(Guid Developer, Guid Title)> SeedAsync(ContentClassification classification = ContentClassification.General)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
        var title = new Title(Guid.NewGuid(), developer.Id, "title-" + Guid.NewGuid().ToString("N")[..8], "A Game", now);
        title.SetPrice(TitlePrice.Fixed(PriceAmount.Usd(1_500)), now);
        title.Classify(classification, adultTitlesOpen: false, now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return (developer.Id, title.Id);
    }

    /// <summary>The platform's on-chain store: invoices a test settles, expires or reverses.</summary>
    private sealed class OnchainRail(TimeProvider time) : IPaymentRail
    {
        private readonly Dictionary<string, RailInvoiceSnapshot> _states = [];

        public RailId Id => RailId.BtcpayOnchain;

        public RailLayer Layer => RailLayer.OnChain;

        public List<PaymentRequestSpec> Created { get; } = [];

        public Task<RailInvoice> CreateAsync(PaymentRequestSpec request, CancellationToken cancellationToken = default)
        {
            Created.Add(request);
            var reference = new RailInvoiceRef(Id, request.Account, Guid.NewGuid().ToString("N"));
            _states[reference.ExternalId] = new RailInvoiceSnapshot(reference, RailInvoiceState.New, RailInvoiceConditions.None);
            return Task.FromResult(new RailInvoice(reference, "bcrt1qplatform", request.Amount, time.GetUtcNow().AddMinutes(15)));
        }

        public Task<RailInvoiceSnapshot> GetAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default) =>
            Task.FromResult(_states[invoice.ExternalId]);

        public Task CancelAsync(RailInvoiceRef invoice, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Set(RailInvoiceRef invoice, RailInvoiceState state, RailInvoiceConditions conditions = RailInvoiceConditions.None) =>
            _states[invoice.ExternalId] = new RailInvoiceSnapshot(invoice, state, conditions);
    }

    private sealed class Clock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }
}
