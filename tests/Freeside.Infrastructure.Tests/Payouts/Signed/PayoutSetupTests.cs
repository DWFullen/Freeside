using System.Text.Json;
using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Onboarding;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payments.Lnurl;
using Freeside.Infrastructure.Payouts;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Payouts.Signed;

/// <summary>
/// The developer's side of payout setup (#76, #84, #88): registering a key pinned on the verified
/// site, drafting a config whose Lightning backup passed the LUD-21 check, and signing it with the
/// developer's own key the way a NIP-07 extension would.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class PayoutSetupTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string _host = "freesidegames.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly SignedPayoutOptions _options = new() { Host = _host, ChangeDelay = TimeSpan.FromHours(72), RelayAdapter = SignedPayoutOptions.FakeRelays };
    private readonly Nip05Sites _sites = new();
    private readonly Probe _probe = new();
    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(Options.Create(new BitcoinOptions { Network = "regtest" }));
        services.AddSingleton<IOptionsMonitor<SignedPayoutOptions>>(new OptionsBox<SignedPayoutOptions>(_options));
        services.AddSingleton<IHttpClientFactory>(_sites);
        services.AddSingleton<Nip05Resolver>();
        services.AddSingleton<INostrRelays>(new FakeNostrRelays());
        services.AddSingleton<ILightningAddressProbe>(_probe);
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddFreesideMessaging();
        services.AddScoped<OnchainPayoutIntake>();
        services.AddScoped<PayoutConfigs>();
        services.AddScoped<PayoutSetup>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        _sites.Dispose();
    }

    [Fact]
    public void A_npub_decodes_to_its_hex_key()
    {
        // NIP-19's example.
        Assert.Equal("7e7e9c42a91bfef19fa929e5fda1b72e0ebc1a4c1141673e2794234d86addf4e",
            PayoutSetup.ParsePubKey("npub10elfcs4fr0l0r8af98jlmgdh9c8tcxjvz9qkw038js35mp4dma8qzvjptg"));
        Assert.Equal(new string('a', 64), PayoutSetup.ParsePubKey(new string('A', 64)));
        Assert.Null(PayoutSetup.ParsePubKey("nsec1vl029mgpspedva04g90vltkh6fvh240zqtv9k0t9af8935ke9laqsnlfe5"));
        Assert.Null(PayoutSetup.ParsePubKey("npub1notakey"));
    }

    [Fact]
    public async Task The_first_key_is_registered_only_when_the_verified_site_serves_it()
    {
        var (developer, site) = await SeedAsync();
        var configs = new SignedConfigs(developer.ToString("D"), _host, nip05: $"_@{site}");

        var missing = await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => With(s => s.RegisterKeyAsync(developer, "_", configs.PubKey, "c", Ct)));
        Assert.Contains(site, missing.Message, StringComparison.Ordinal);

        _sites.Pin($"_@{site}", configs.PubKey);
        Assert.True(await With(s => s.RegisterKeyAsync(developer, "_", configs.PubKey, "c", Ct)));
        var view = await With(s => _services.CreateScope().ServiceProvider.GetRequiredService<PayoutConfigs>().TransparencyAsync(developer, Ct));
        Assert.Equal(($"_@{site}", configs.PubKey), (view.Nip05, view.PubKey));

        // A different key on the same site is a change: it waits for review.
        var other = SignedConfigs.PubKeyOf(SignedConfigs.RandomSecret());
        _sites.Pin($"_@{site}", other);
        Assert.False(await With(s => s.RegisterKeyAsync(developer, "_", other, "c", Ct)));
    }

    [Fact]
    public async Task A_developer_without_a_verified_site_cant_register_a_key()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = DateTimeOffset.UtcNow };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", DateTimeOffset.UtcNow);
        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);

        var ex = await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => With(s => s.RegisterKeyAsync(developer.Id, "_", new string('a', 64), "c", Ct)));
        Assert.Contains("no verified site", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_draft_signed_by_the_developers_key_is_accepted_and_the_next_one_waits_out_the_delay()
    {
        var (developer, configs) = await RegisteredAsync();

        var draft = await With(s => s.DraftAsync(developer, Input(configs, lightning: "pay@wallet.example"), Ct));
        Assert.Equal(1, draft.Seq);
        Assert.Equal(["lnurl-verify"], draft.LightningPriority);
        Assert.Equal(["btcpay-onchain"], draft.OnChainPriority);
        Assert.Contains("pay@wallet.example", _probe.Probed);
        var id = await With(s => _services.CreateScope().ServiceProvider.GetRequiredService<PayoutConfigs>().SubmitAsync(developer, draft.PayloadJson, Sign(draft, configs), "c", Ct));

        var next = await With(s => s.DraftAsync(developer, Input(configs, strike: "studio", lightning: "pay@wallet.example"), Ct));
        Assert.Equal((2L, ""), (next.Seq, ""));
        Assert.Equal(id, JsonDocument.Parse(next.PayloadJson).RootElement.GetProperty("prev").GetString());
        Assert.True(next.NotBefore >= DateTimeOffset.UtcNow + _options.ChangeDelay);
        Assert.Equal(["strike", "lnurl-verify"], next.LightningPriority);
        await With(s => _services.CreateScope().ServiceProvider.GetRequiredService<PayoutConfigs>().SubmitAsync(developer, next.PayloadJson, Sign(next, configs), "c", Ct));
    }

    [Fact]
    public async Task Drafts_need_a_wallet_key_and_a_lightning_backup_that_supports_verify()
    {
        var (developer, configs) = await RegisteredAsync();

        await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => With(s => s.DraftAsync(developer, Input(configs) with { OnchainKey = "" }, Ct)));
        await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => With(s => s.DraftAsync(developer, Input(configs) with { OnchainKey = "bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080" }, Ct)));
        _probe.Refuse = true;
        var ex = await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => With(s => s.DraftAsync(developer, Input(configs, lightning: "pay@novrfy.example"), Ct)));
        Assert.Contains("LUD-21", ex.Message, StringComparison.Ordinal);
    }

    private static PayoutDraftInput Input(SignedConfigs configs, string? strike = null, string? lightning = null) =>
        new(strike, configs.Descriptor, lightning, StrikeFirstForLightning: true, Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));

    /// <summary>What a NIP-07 extension does with the unsigned event.</summary>
    private static string Sign(PayoutDraft draft, SignedConfigs configs)
    {
        using var unsigned = JsonDocument.Parse(draft.UnsignedEventJson);
        var root = unsigned.RootElement;
        Assert.Equal(configs.PubKey, root.GetProperty("pubkey").GetString());
        var tags = root.GetProperty("tags").EnumerateArray().Select(t => (IReadOnlyList<string>)[.. t.EnumerateArray().Select(v => v.GetString()!)]).ToList();
        return NostrEvent.Sign(configs.SecretKey, root.GetProperty("created_at").GetInt64(), root.GetProperty("kind").GetInt32(), tags, root.GetProperty("content").GetString()!).ToJson();
    }

    private async Task<(Guid Developer, SignedConfigs Configs)> RegisteredAsync()
    {
        var (developer, site) = await SeedAsync();
        var configs = new SignedConfigs(developer.ToString("D"), _host, nip05: $"_@{site}");
        _sites.Pin(configs.Nip05, configs.PubKey);
        Assert.True(await With(s => s.RegisterKeyAsync(developer, "_", configs.PubKey, "c", Ct)));
        return (developer, configs);
    }

    private async Task<(Guid Developer, string Site)> SeedAsync()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var site = Guid.NewGuid().ToString("N")[..10] + ".example";
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var slug = "dev-" + Guid.NewGuid().ToString("N")[..12];
        var developer = new Developer(Guid.NewGuid(), user.Id, slug, "Studio", now);
        var application = new DeveloperApplication(Guid.NewGuid(), user.Id, slug, "Studio", site, new string('0', 32), now);
        application.MarkSiteVerified(now);
        application.AcceptAgreement("v", now);
        application.Submit([], now);
        application.Approve(developer.Id, "automatic", null, now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        db.Add(application);
        await db.SaveChangesAsync(Ct);
        return (developer.Id, site);
    }

    private async Task<T> With<T>(Func<PayoutSetup, Task<T>> action)
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<PayoutSetup>());
    }

    private sealed class Probe : ILightningAddressProbe
    {
        public List<string> Probed { get; } = [];

        public bool Refuse { get; set; }

        public Task ProbeAsync(string account, CancellationToken cancellationToken = default)
        {
            Probed.Add(account);
            return Refuse ? throw new RailAccountRejectedException($"{account} returned no invoice with a LUD-21 verify URL") : Task.CompletedTask;
        }
    }
}
