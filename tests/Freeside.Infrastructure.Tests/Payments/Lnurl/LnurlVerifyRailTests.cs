using System.Net;
using Freeside.Core.Bitcoin;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payments.Lnurl;
using Freeside.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using M = Freeside.Infrastructure.Tests.Payments.Lnurl.LnurlMisbehavior;

namespace Freeside.Infrastructure.Tests.Payments.Lnurl;

/// <summary>
/// The LUD-21 rail against a fake provider (#93): settled only with a preimage that hashes to the
/// invoice's payment hash, every payments.md §4.4 check before the invoice is shown, and a
/// misbehaving provider costs only its own developer.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class LnurlVerifyRailTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const long _amount = 21_000_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new();
    private FakeLnurlProvider _provider = null!;
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        _provider = await FakeLnurlProvider.StartAsync();
        _services = Services(allowLoopback: true);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private LnurlVerifyRail Rail => _services.GetRequiredService<LnurlVerifyRail>();

    [Fact]
    public async Task A_paid_invoice_is_settled_once_the_provider_shows_the_preimage()
    {
        var invoice = await CreateAsync();
        Assert.StartsWith("lnbcrt", invoice.Destination, StringComparison.Ordinal);
        Assert.Equal(_amount, invoice.Amount.Value);
        Assert.Equal(RailInvoiceState.New, (await Rail.GetAsync(invoice.Ref, Ct)).State);

        _provider.Pay(invoice.Ref.ExternalId);

        Assert.Equal(RailInvoiceState.Settled, (await Rail.GetAsync(invoice.Ref, Ct)).State);
    }

    [Fact]
    public async Task An_unpaid_invoice_expires_only_after_the_grace_period()
    {
        var invoice = await CreateAsync();

        _clock.Advance(TimeSpan.FromSeconds(_provider.ExpirySeconds) + TimeSpan.FromMinutes(1));
        Assert.Equal(RailInvoiceState.New, (await Rail.GetAsync(invoice.Ref, Ct)).State);

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(RailInvoiceState.Expired, (await Rail.GetAsync(invoice.Ref, Ct)).State);
    }

    [Theory]
    [InlineData(M.SettledWithWrongPreimage)]
    [InlineData(M.SettledWithoutPreimage)]
    [InlineData(M.VerifyDescribesAnotherInvoice)]
    public async Task A_settlement_claim_without_proof_goes_to_review(M misbehavior)
    {
        await CreateAsync(); // Something for VerifyDescribesAnotherInvoice to point at.
        var invoice = await CreateAsync();
        _provider.Mode = misbehavior;

        var snapshot = await Rail.GetAsync(invoice.Ref, Ct);

        // An unmapped state: PaymentStateMachine sends it to review, never to Paid.
        Assert.Equal((RailInvoiceState)0, snapshot.State);
        Assert.Equal(ReviewReasons.Unmapped, PaymentStateMachine.Decide(PaymentState.AwaitingPayment, snapshot).ReviewReason);
    }

    [Theory]
    [InlineData(M.NoVerifyUrl)]
    [InlineData(M.WrongAmount)]
    [InlineData(M.WrongDescriptionHash)]
    [InlineData(M.MainnetInvoice)]
    [InlineData(M.Down)]
    [InlineData(M.RedirectsToMetadata)]
    [InlineData(M.HugeResponse)]
    [InlineData(M.HttpsElsewhereCallback)]
    public async Task A_provider_that_fails_a_check_rejects_only_that_developer(M misbehavior)
    {
        _provider.Mode = misbehavior;

        var error = await Assert.ThrowsAsync<RailAccountRejectedException>(() => CreateAsync());

        Assert.Equal(_provider.Address, error.Account);
        Assert.DoesNotContain("169.254", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_amount_outside_the_providers_limits_is_refused()
    {
        _provider.MaxSendable = _amount - 1_000;

        await Assert.ThrowsAsync<RailAccountRejectedException>(() => CreateAsync());
    }

    [Fact]
    public async Task An_already_expired_invoice_is_refused()
    {
        _provider.ExpirySeconds = 0;

        await Assert.ThrowsAsync<RailAccountRejectedException>(() => CreateAsync());
    }

    [Fact]
    public async Task A_provider_that_goes_down_after_issuing_leaves_the_invoice_open()
    {
        var invoice = await CreateAsync();
        _provider.Mode = M.Down;

        await Assert.ThrowsAsync<RailAccountRejectedException>(() => Rail.GetAsync(invoice.Ref, Ct));
    }

    [Fact]
    public async Task Outside_regtest_a_loopback_provider_is_never_contacted()
    {
        await using var services = Services(allowLoopback: false);
        var rail = services.GetRequiredService<LnurlVerifyRail>();

        await Assert.ThrowsAsync<RailAccountRejectedException>(() =>
            rail.CreateAsync(new PaymentRequestSpec(_provider.Address, "order-1", new MilliSats(_amount), "corr-1"), Ct));
        Assert.Empty(_provider.Invoices);
    }

    [Fact]
    public async Task The_poller_queues_a_settled_invoice_and_the_handler_marks_it_paid()
    {
        RailInvoiceRef invoice;
        await using (var scope = _services.CreateAsyncScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentService>();
            invoice = (await payments.CreateAsync(new RailRoute(Rail, _provider.Address), "order-1", new MilliSats(_amount), "corr-" + Guid.NewGuid().ToString("N"), Ct)).Ref;
        }

        var poller = _services.GetRequiredService<LnurlVerifyPoller>();
        Assert.Equal(0, await poller.PollOnceAsync(Ct) - await poller.PollOnceAsync(Ct)); // Unpaid: nothing queued for it.

        _provider.Pay(invoice.ExternalId);
        Assert.True(await poller.PollOnceAsync(Ct) >= 1);
        Assert.Equal(0, await CountQueuedAsync(invoice) - 1);

        await using (var scope = _services.CreateAsyncScope())
        {
            var decision = await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(invoice, "lnurl-verify-poll", "test", Ct);
            Assert.Equal(PaymentState.Paid, decision!.Target);
        }

        // Paid is closed: the poller stops asking.
        _provider.Mode = M.Down;
        await poller.PollOnceAsync(Ct);
        Assert.Equal(1, await CountQueuedAsync(invoice));
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.5.4")]
    [InlineData("192.168.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("224.0.0.1")]
    public void Internal_addresses_are_not_public(string address) =>
        Assert.False(OutboundAddressGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:1.1.1.1")]
    public void Internet_addresses_are_public(string address) =>
        Assert.True(OutboundAddressGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("dev@example.com", true, "https://example.com/.well-known/lnurlp/dev")]
    [InlineData("Dev.Name+tag@Example.COM", true, "https://example.com/.well-known/lnurlp/dev.name+tag")]
    [InlineData("dev@127.0.0.1:8080", false, null)]
    [InlineData("dev@example.com:8443", false, null)]
    [InlineData("dev@localhost", false, null)]
    [InlineData("dev@10.0.0.1", false, null)]
    [InlineData("dev@exa mple.com", false, null)]
    [InlineData("@example.com", false, null)]
    [InlineData("dev@", false, null)]
    [InlineData("dev/../x@example.com", false, null)]
    public void Lightning_addresses_parse_strictly(string value, bool valid, string? endpoint)
    {
        Assert.Equal(valid, LightningAddress.TryParse(value, allowLoopback: false, out var address));
        Assert.Equal(endpoint, address?.PayEndpoint(allowLoopback: false).AbsoluteUri);
    }

    private Task<RailInvoice> CreateAsync() =>
        Rail.CreateAsync(new PaymentRequestSpec(_provider.Address, "order-1", new MilliSats(_amount), "corr-1"), Ct);

    private async Task<long> CountQueuedAsync(RailInvoiceRef invoice) =>
        await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM inbox_messages WHERE source = 'lnurl-verify' AND dedupe_key LIKE '{invoice.ExternalId}:%'");

    private ServiceProvider Services(bool allowLoopback)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lnurl:AllowLoopback"] = allowLoopback ? "true" : "false",
            ["Bitcoin:Network"] = "regtest",
        }).Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddOptions<BitcoinOptions>().BindConfiguration(BitcoinOptions.SectionName);
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped(p => new PaymentService(
            p.GetRequiredService<FreesideDbContext>(), p.GetRequiredService<IUnitOfWork>(), p.GetRequiredService<ILedgerWriter>(),
            p.GetServices<IPaymentRail>(), [], _clock, NullLogger<PaymentService>.Instance));
        services.AddFreesideMessaging();
        services.AddLnurlRail();
        services.AddSingleton<LnurlVerifyPoller>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class Clock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }
}
