using System.Net;
using System.Text;
using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payouts;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Freeside.Infrastructure.Tests.Payouts.Signed;

/// <summary>
/// Signed payout configs end to end (#87; project.md P4; payments.md §3 to §6): what is accepted,
/// what checkout refuses with no failover, and what someone who can only write to the database
/// can't do: swap a destination, edit a stored config or binding, or hide a newer config.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class PayoutConfigsTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string _host = "freesidegames.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _clock = new();
    private readonly SignedPayoutOptions _options = new() { Host = _host, ChangeDelay = TimeSpan.FromHours(72), RelayAdapter = SignedPayoutOptions.FakeRelays };
    private readonly FakeNostrRelays _relays = new();
    private readonly Nip05Sites _sites = new();
    private ServiceProvider _services = null!;

    public ValueTask InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(Options.Create(new BitcoinOptions { Network = "regtest" }));
        services.AddSingleton<IOptionsMonitor<SignedPayoutOptions>>(new OptionsBox<SignedPayoutOptions>(_options));
        services.AddSingleton<IHttpClientFactory>(_sites);
        services.AddSingleton<Nip05Resolver>();
        services.AddSingleton<INostrRelays>(_relays);
        services.AddScoped(_ => PostgresFixture.CreateContext(postgres.AppConnectionString));
        services.AddScoped<IUnitOfWork>(p => new EfUnitOfWork(p.GetRequiredService<FreesideDbContext>()));
        services.AddScoped<ILedgerWriter>(p => new EfLedgerWriter(p.GetRequiredService<FreesideDbContext>()));
        services.AddFreesideMessaging();
        services.AddScoped<OnchainPayoutIntake>();
        services.AddScoped<PayoutConfigs>();
        _services = services.BuildServiceProvider(validateScopes: true);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task A_first_config_is_accepted_published_and_checkout_builds_its_plan_from_it()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();

        var eventId = await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        await SeedStoreAsync(developer, configs.Descriptor);
        var verification = await VerifyAsync(developer);

        Assert.Equal(first.EventId, eventId);
        Assert.Single(_relays.Published, e => e.Id == eventId);
        Assert.Null(verification.Refusal);
        Assert.Equal([RailId.Strike, RailId.LnurlVerify], verification.Plan!.Lightning.Select(c => c.Rail));
        Assert.Equal("studio", verification.Plan.Lightning[0].Account);
        Assert.Equal("store-" + developer.ToString("N")[..8], Assert.Single(verification.Plan.OnChain).Account);
        Assert.Equal(1, await LedgerCountAsync(developer, PayoutConfigs.Accepted));
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM jobs WHERE dedupe_key LIKE 'payout:onchain-store:{developer:N}:%'"));
    }

    [Fact]
    public async Task The_payload_is_stored_encrypted_and_the_public_view_never_shows_it()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));

        var stored = await PostgresFixture.ScalarAsync<string>(postgres.SuperuserConnectionString,
            $"SELECT payload_protected FROM payout_configs WHERE developer_id = '{developer}'");
        var view = await WithConfigsAsync(c => c.TransparencyAsync(developer, Ct));

        Assert.DoesNotContain(configs.Descriptor, stored, StringComparison.Ordinal);
        Assert.DoesNotContain("studio@wallet", stored, StringComparison.Ordinal);
        Assert.Equal(configs.PubKey, view.PubKey);
        Assert.Equal([first.EventId], view.Chain);
        Assert.DoesNotContain(configs.Descriptor, view.ActiveEventJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wrong-host")]
    [InlineData("wrong-network")]
    [InlineData("other-key")]
    [InlineData("other-nip05")]
    [InlineData("pin-other-key")]
    [InlineData("pin-missing")]
    [InlineData("too-few-relays")]
    [InlineData("onchain-is-mainnet")]
    public async Task A_config_that_fails_a_check_is_refused_and_nothing_is_stored(string problem)
    {
        var (developer, configs) = await OnboardAsync();
        switch (problem)
        {
            case "wrong-host": configs.Host = "freeside.example"; break;
            case "wrong-network": configs.Network = "signet"; break;
            case "other-key":
                configs.SecretKey = SignedConfigs.RandomSecret();
                configs.PubKey = SignedConfigs.PubKeyOf(configs.SecretKey);
                _sites.Pin(configs.Nip05, configs.PubKey);
                break;
            case "other-nip05": configs.Nip05 = "_@attacker.example"; _sites.Pin(configs.Nip05, configs.PubKey); break;
            case "pin-other-key": _sites.Pin(configs.Nip05, SignedConfigs.PubKeyOf(SignedConfigs.RandomSecret())); break;
            case "pin-missing": _sites.Serve(configs.Nip05, HttpStatusCode.NotFound, "{}"); break;
            case "too-few-relays": _relays.Accepting = 1; break;
            case "onchain-is-mainnet": configs.Descriptor = new NBitcoin.ExtKey().Derive(new NBitcoin.KeyPath("84'/0'/0'")).Neuter().ToString(NBitcoin.Network.Main); break;
        }

        var first = configs.Signed();

        await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct)));
        Assert.Equal(0L, await ConfigCountAsync(developer));
    }

    [Fact]
    public async Task A_change_must_chain_from_the_current_config_and_wait_out_the_delay()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();

        var tooSoon = configs.Signed(seq: 2, prev: first.EventId, notBefore: now + 3600);
        var wrongPrev = configs.Signed(seq: 2, prev: new string('a', 64), notBefore: now + (73 * 3600));
        var skipped = configs.Signed(seq: 3, prev: first.EventId, notBefore: now + (73 * 3600));
        var good = configs.Signed(seq: 2, prev: first.EventId, notBefore: now + (72 * 3600));

        foreach (var bad in new[] { tooSoon, wrongPrev, skipped })
        {
            await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => WithConfigsAsync(c => c.SubmitAsync(developer, bad.Payload, bad.Event, "corr-2", Ct)));
        }

        await WithConfigsAsync(c => c.SubmitAsync(developer, good.Payload, good.Event, "corr-2", Ct));
        await SeedStoreAsync(developer, configs.Descriptor);

        Assert.Equal(first.EventId, (await VerifyAsync(developer)).EventId);
        _clock.Advance(TimeSpan.FromHours(72));
        Assert.Equal(good.EventId, (await VerifyAsync(developer)).EventId);
        var view = await WithConfigsAsync(c => c.TransparencyAsync(developer, Ct));
        Assert.Equal([first.EventId, good.EventId], view.Chain);
    }

    [Fact]
    public async Task A_change_sends_a_notice_whose_link_cancels_it_and_locks_changes_until_review()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        await SeedStoreAsync(developer, configs.Descriptor);
        Assert.Equal(0L, await OutboxCountAsync(developer));
        var change = configs.Signed(seq: 2, prev: first.EventId, notBefore: _clock.GetUtcNow().ToUnixTimeSeconds() + (72 * 3600));
        await WithConfigsAsync(c => c.SubmitAsync(developer, change.Payload, change.Event, "corr-2", Ct));

        Assert.Equal(1L, await OutboxCountAsync(developer));
        var payload = await PostgresFixture.ScalarAsync<string>(postgres.SuperuserConnectionString,
            $"SELECT payload::text FROM outbox_messages WHERE message_type = '{PayoutConfigs.ChangePendingMessageType}' AND payload::text LIKE '%{developer}%'");
        var url = new Uri(System.Text.Json.JsonDocument.Parse(payload).RootElement.GetProperty("CancelUrl").GetString()!);
        Assert.Equal($"https://{_host}/payouts/cancel", url.GetLeftPart(UriPartial.Path));
        var token = Uri.UnescapeDataString(url.Query["?t=".Length..]);

        var target = await WithConfigsAsync(c => Task.FromResult(c.ReadCancelToken(token)));
        Assert.Equal((developer, change.EventId), target);
        Assert.Null(await WithConfigsAsync(c => Task.FromResult(c.ReadCancelToken(token + "x"))));
        Assert.True(await WithConfigsAsync(c => c.CancelPendingAsync(developer, change.EventId, "cancel-link", "corr-3", Ct)));
        Assert.False(await WithConfigsAsync(c => c.CancelPendingAsync(developer, change.EventId, "cancel-link", "corr-3", Ct)));

        // The cancelled config never becomes active, and nothing new is accepted until an operator unlocks.
        _clock.Advance(TimeSpan.FromHours(73));
        Assert.Equal(first.EventId, (await VerifyAsync(developer)).EventId);
        Assert.Null((await WithConfigsAsync(c => c.TransparencyAsync(developer, Ct))).PendingEventJson);
        var next = configs.Signed(seq: 3, prev: change.EventId, notBefore: _clock.GetUtcNow().ToUnixTimeSeconds() + (72 * 3600));
        await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => WithConfigsAsync(c => c.SubmitAsync(developer, next.Payload, next.Event, "corr-4", Ct)));
        await WithConfigsAsync(c => c.UnlockChangesAsync(developer, "operator:alice", "Developer confirmed the cancel was theirs.", Ct));
        await WithConfigsAsync(c => c.SubmitAsync(developer, next.Payload, next.Event, "corr-4", Ct));
        Assert.Equal(2, await LedgerCountAsync(developer, PayoutConfigs.ChangesLocked) + await LedgerCountAsync(developer, PayoutConfigs.ChangesUnlocked));
    }

    [Fact]
    public async Task An_active_config_cant_be_cancelled()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));

        Assert.False(await WithConfigsAsync(c => c.CancelPendingAsync(developer, first.EventId, "cancel-link", "corr-2", Ct)));
        Assert.False(await WithConfigsAsync(c => c.ChangesLockedAsync(developer, Ct)));
    }

    private Task<long> OutboxCountAsync(Guid developer) =>
        PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM outbox_messages WHERE message_type = '{PayoutConfigs.ChangePendingMessageType}' AND payload::text LIKE '%{developer}%'");

    [Fact]
    public async Task A_database_writer_who_inserts_their_own_config_gets_the_sale_refused_not_redirected()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        await SeedStoreAsync(developer, configs.Descriptor);

        // The attacker signs a seq 2 config with their own key, naming their own xpub, active now.
        var attacker = new SignedConfigs(developer.ToString("D"), _host) { SecretKey = SignedConfigs.RandomSecret() };
        attacker.PubKey = SignedConfigs.PubKeyOf(attacker.SecretKey);
        var payload = attacker.PayloadJson(seq: 2, prev: first.EventId);
        var commitment = attacker.Commit(payload);
        await using (var scope = _services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
            db.PayoutConfigs.Add(new PayoutConfigRecord
            {
                DeveloperId = developer, Seq = 2, EventId = commitment.Id, EventJson = commitment.ToJson(),
                PayloadProtected = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Freeside.Payouts.SignedConfig.v1").Protect(payload),
                PayloadSha256 = PayoutPayload.Parse(payload).Sha256, NotBefore = DateTimeOffset.FromUnixTimeSeconds(0), CreatedAt = _clock.GetUtcNow(), CorrelationId = "attack",
            });
            await db.SaveChangesAsync(Ct);
        }

        var verification = await VerifyAsync(developer);

        Assert.Null(verification.Plan);
        Assert.Equal("binding-mismatch", verification.Refusal);
        Assert.Equal(1, await LedgerCountAsync(developer, PayoutConfigs.VerificationFailed));
    }

    [Fact]
    public async Task A_database_writer_cannot_approve_a_new_binding_without_the_live_pin_catching_it()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        await SeedStoreAsync(developer, configs.Descriptor);

        // The attacker binds their own key under the developer's identifier; the developer's site still pins the real key.
        var attacker = new SignedConfigs(developer.ToString("D"), _host) { SecretKey = SignedConfigs.RandomSecret() };
        attacker.PubKey = SignedConfigs.PubKeyOf(attacker.SecretKey);
        attacker.Nip05 = configs.Nip05;
        await WithConfigsAsync(c => c.BindAsync(developer, configs.Nip05, attacker.PubKey, "onboarding", "attack", Ct));
        var forged = attacker.Signed(seq: 2, prev: first.EventId);
        await InsertRawAsync(developer, 2, forged);

        var verification = await VerifyAsync(developer);

        Assert.Null(verification.Plan);
        Assert.Equal("pin-other-key", verification.Refusal);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, false)]
    [InlineData(HttpStatusCode.OK, "{\"names\":{}}", true)]
    [InlineData(HttpStatusCode.Found, "", true)]
    public async Task When_the_site_stops_answering_a_recent_pin_is_used_but_a_wrong_answer_refuses_at_once(HttpStatusCode status, string? body, bool refused)
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        await SeedStoreAsync(developer, configs.Descriptor);
        Assert.Null((await VerifyAsync(developer)).Refusal);

        _clock.Advance(TimeSpan.FromMinutes(11));
        _sites.Serve(configs.Nip05, status, body ?? "");

        Assert.Equal(refused, (await VerifyAsync(developer)).Refusal is not null);
        _clock.Advance(TimeSpan.FromHours(25));
        Assert.NotNull((await VerifyAsync(developer)).Refusal);
    }

    [Fact]
    public async Task Stored_configs_and_bindings_cannot_be_edited_or_deleted_by_the_app()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));

        foreach (var sql in new[]
        {
            $"UPDATE payout_configs SET not_before = now() WHERE developer_id = '{developer}'",
            $"DELETE FROM payout_configs WHERE developer_id = '{developer}'",
            $"UPDATE payout_bindings SET pub_key = repeat('a', 64) WHERE developer_id = '{developer}'",
            $"DELETE FROM payout_bindings WHERE developer_id = '{developer}'",
        })
        {
            await Assert.ThrowsAsync<PostgresException>(() => PostgresFixture.ExecuteAsync(postgres.AppConnectionString, sql));
        }

        Assert.Equal(1L, await ConfigCountAsync(developer));
    }

    [Fact]
    public async Task The_relay_watcher_freezes_a_developer_whose_key_signed_a_config_the_platform_does_not_have()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        await SeedStoreAsync(developer, configs.Descriptor);
        var watcher = new PayoutRelayWatcher(_services.GetRequiredService<IServiceScopeFactory>(), _relays,
            new OptionsBox<SignedPayoutOptions>(_options), _clock, NullLogger<PayoutRelayWatcher>.Instance);

        await watcher.RunOnceAsync(Ct);
        Assert.False(await WithConfigsAsync(c => c.FrozenAsync(developer, Ct)));

        // Someone with the key (or the database) signs and publishes a seq 2 the platform never accepted.
        _relays.Add(configs.Commit(configs.PayloadJson(seq: 2, prev: first.EventId)));
        await watcher.RunOnceAsync(Ct);

        Assert.True(await WithConfigsAsync(c => c.FrozenAsync(developer, Ct)));
        Assert.Equal("frozen", (await VerifyAsync(developer)).Refusal);
        var next = configs.Signed(seq: 2, prev: first.EventId, notBefore: _clock.GetUtcNow().ToUnixTimeSeconds() + (72 * 3600));
        await Assert.ThrowsAsync<PayoutConfigRejectedException>(() => WithConfigsAsync(c => c.SubmitAsync(developer, next.Payload, next.Event, "corr-2", Ct)));

        await WithConfigsAsync(c => c.SetFrozenAsync(developer, frozen: false, "operator@freeside", "reviewed", Ct));
        Assert.Null((await VerifyAsync(developer)).Refusal);
    }

    [Fact]
    public async Task The_relay_watcher_freezes_on_two_configs_at_the_same_seq_and_republishes_the_chain()
    {
        var (developer, configs) = await OnboardAsync();
        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));
        var watcher = new PayoutRelayWatcher(_services.GetRequiredService<IServiceScopeFactory>(), _relays,
            new OptionsBox<SignedPayoutOptions>(_options), _clock, NullLogger<PayoutRelayWatcher>.Instance);
        var relays = new FakeNostrRelays();
        var fresh = new PayoutRelayWatcher(_services.GetRequiredService<IServiceScopeFactory>(), relays,
            new OptionsBox<SignedPayoutOptions>(_options), _clock, NullLogger<PayoutRelayWatcher>.Instance);

        await fresh.RunOnceAsync(Ct);
        Assert.Contains(relays.Published, e => e.Id == first.EventId);

        _relays.Add(configs.Commit(configs.PayloadJson(seq: 1)));
        await watcher.RunOnceAsync(Ct);

        Assert.True(await WithConfigsAsync(c => c.FrozenAsync(developer, Ct)));
    }

    [Fact]
    public async Task Checkout_refuses_a_developer_with_no_config_or_whose_store_is_not_ready()
    {
        var (developer, configs) = await OnboardAsync();
        Assert.Equal("no-config", (await VerifyAsync(developer)).Refusal);

        var first = configs.Signed();
        await WithConfigsAsync(c => c.SubmitAsync(developer, first.Payload, first.Event, "corr-1", Ct));

        Assert.Equal("store-not-ready", (await VerifyAsync(developer)).Refusal);
    }

    private async Task<(Guid Developer, SignedConfigs Configs)> OnboardAsync()
    {
        var developer = await SeedDeveloperAsync();
        var configs = new SignedConfigs(developer.ToString("D"), _host, nip05: $"_@{developer:N}.example");
        _sites.Pin(configs.Nip05, configs.PubKey);
        await WithConfigsAsync(c => c.BindAsync(developer, configs.Nip05, configs.PubKey, "onboarding", "corr-bind", Ct));
        return (developer, configs);
    }

    private async Task InsertRawAsync(Guid developer, long seq, (string Payload, string Event, string EventId) config)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
        db.PayoutConfigs.Add(new PayoutConfigRecord
        {
            DeveloperId = developer, Seq = seq, EventId = config.EventId, EventJson = config.Event,
            PayloadProtected = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Freeside.Payouts.SignedConfig.v1").Protect(config.Payload),
            PayloadSha256 = PayoutPayload.Parse(config.Payload).Sha256, NotBefore = DateTimeOffset.FromUnixTimeSeconds(0), CreatedAt = _clock.GetUtcNow(), CorrelationId = "attack",
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<T> WithConfigsAsync<T>(Func<PayoutConfigs, Task<T>> action)
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<PayoutConfigs>());
    }

    private async Task WithConfigsAsync(Func<PayoutConfigs, Task> action)
    {
        await using var scope = _services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<PayoutConfigs>());
    }

    private Task<PayoutVerification> VerifyAsync(Guid developer) => WithConfigsAsync(c => c.VerifyAsync(developer, Ct));

    private Task<long> ConfigCountAsync(Guid developer) =>
        PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString, $"SELECT count(*) FROM payout_configs WHERE developer_id = '{developer}'");

    private async Task<int> LedgerCountAsync(Guid developer, string entryType)
    {
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var subject = developer.ToString("D");
        return db.LedgerEntries.Count(e => e.SubjectType == PayoutConfigs.SubjectType && e.SubjectId == subject && e.EntryType == entryType);
    }

    private async Task SeedStoreAsync(Guid developer, string descriptor)
    {
        var key = OnchainPayoutKey.Parse(descriptor, BitcoinNetwork.Regtest);
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        db.OnchainPayoutStores.Add(new OnchainPayoutStore(Guid.NewGuid(), developer, "store-" + developer.ToString("N")[..8], BitcoinNetwork.Regtest,
            key.ScriptType, "protected", key.Sha256, "corr-store", _clock.GetUtcNow()));
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Guid> SeedDeveloperAsync()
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

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
