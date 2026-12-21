using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Payments.Btcpay;
using Freeside.Infrastructure.Payouts;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using Npgsql;

namespace Freeside.Infrastructure.Tests.Payouts;

/// <summary>
/// Store provisioning against a stub that answers like BTCPay 2.5.1 (#83): the key is set once,
/// a retry reuses the store it made, and a store that doesn't match the key is never recorded.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class BtcpayStoreProvisionerTests(PostgresFixture postgres) : IDisposable
{
    private static readonly ExtKey _master = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StubStores _btcpay = new();
    private readonly EphemeralDataProtectionProvider _protection = new();

    public void Dispose() => _btcpay.Dispose();

    [Fact]
    public async Task A_new_key_gets_a_watch_only_store_recorded_encrypted_with_a_ledger_entry()
    {
        var developerId = await SeedDeveloperAsync();
        var key = Key();

        var storeId = await ProvisionAsync(developerId, key);

        var created = Assert.Single(_btcpay.Stores.Values);
        Assert.Equal(storeId, created.Id);
        Assert.Equal(key.BtcpayDerivationScheme, created.Scheme);
        Assert.Equal(1, _btcpay.KeyWrites);

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var row = await db.OnchainPayoutStores.AsNoTracking().SingleAsync(s => s.DeveloperId == developerId, Ct);
        Assert.Equal((storeId, BitcoinNetwork.Regtest, key.Sha256), (row.BtcpayStoreId, row.Network, row.DescriptorSha256));
        Assert.DoesNotContain("tpub", row.DescriptorProtected, StringComparison.Ordinal);
        Assert.Equal(key.Descriptor, _protection.CreateProtector(BtcpayStoreProvisioner.DescriptorPurpose).Unprotect(row.DescriptorProtected));
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE entry_type = 'payout.onchain-store-provisioned' AND subject_id = '{developerId:D}' AND next_state = '{storeId}'"));
    }

    [Fact]
    public async Task Provisioning_the_same_key_again_returns_the_recorded_store_without_asking_BTCPay()
    {
        var developerId = await SeedDeveloperAsync();
        var key = Key();
        var first = await ProvisionAsync(developerId, key);
        var requests = _btcpay.Requests.Count;

        Assert.Equal(first, await ProvisionAsync(developerId, key));
        Assert.Equal(requests, _btcpay.Requests.Count);
    }

    [Fact]
    public async Task A_retry_after_the_store_was_made_reuses_it_and_never_sets_its_key_again()
    {
        var developerId = await SeedDeveloperAsync();
        var key = Key();
        var existing = _btcpay.AddStore(BtcpayStoreProvisioner.StoreName(developerId, key), key.BtcpayDerivationScheme);

        Assert.Equal(existing, await ProvisionAsync(developerId, key));
        Assert.Equal(0, _btcpay.KeyWrites);
        Assert.Single(_btcpay.Stores);
    }

    [Fact]
    public async Task A_store_found_with_another_key_is_never_overwritten_or_recorded()
    {
        var developerId = await SeedDeveloperAsync();
        var key = Key();
        _btcpay.AddStore(BtcpayStoreProvisioner.StoreName(developerId, key), Key().BtcpayDerivationScheme);

        await Assert.ThrowsAsync<StoreProvisioningException>(() => ProvisionAsync(developerId, key));
        Assert.Equal(0, _btcpay.KeyWrites);
        Assert.Equal(0L, await CountAsync(developerId));
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("hot-wallet")]
    [InlineData("lightning")]
    [InlineData("high-speed")]
    public async Task A_store_that_does_not_match_what_was_asked_is_not_recorded(string tamper)
    {
        var developerId = await SeedDeveloperAsync();
        _btcpay.Tamper = tamper;

        var ex = await Assert.ThrowsAsync<StoreProvisioningException>(() => ProvisionAsync(developerId, Key()));

        Assert.DoesNotContain("tpub", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0L, await CountAsync(developerId));
    }

    [Fact]
    public async Task A_key_for_another_network_is_refused_before_BTCPay_is_asked()
    {
        var developerId = await SeedDeveloperAsync();
        var signetKey = OnchainPayoutKey.Parse(_master.Derive(new KeyPath("84'/1'/0'")).Neuter().ToString(NBitcoin.Network.TestNet), BitcoinNetwork.Signet);

        await Assert.ThrowsAsync<PayoutKeyRejectedException>(() => ProvisionAsync(developerId, signetKey));
        Assert.Empty(_btcpay.Requests);
    }

    [Theory]
    [InlineData("UPDATE onchain_payout_stores SET btcpay_store_id = 'other'")]
    [InlineData("DELETE FROM onchain_payout_stores")]
    public async Task Recorded_stores_are_insert_only_even_for_the_owner(string sql)
    {
        await ProvisionAsync(await SeedDeveloperAsync(), Key());

        var ex = await Assert.ThrowsAsync<PostgresException>(() => PostgresFixture.ExecuteAsync(postgres.MigratorConnectionString, sql));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, ex.SqlState);
    }

    private static OnchainPayoutKey Key() =>
        OnchainPayoutKey.Parse(new ExtKey().Derive(new KeyPath("84'/1'/0'")).Neuter().ToString(NBitcoin.Network.RegTest), BitcoinNetwork.Regtest);

    private async Task<string> ProvisionAsync(Guid developerId, OnchainPayoutKey key)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var options = StubBtcpay.Options();
        options.ProvisioningApiKey = "provisioning-key";
        var clients = new BtcpayClientFactory(new Clients(_btcpay), new OptionsBox<BtcpayOptions>(options));
        var provisioner = new BtcpayStoreProvisioner(clients, db, new EfUnitOfWork(db), new EfLedgerWriter(db), _protection,
            StubBtcpay.Bitcoin(BitcoinNetwork.Regtest), TimeProvider.System, NullLogger<BtcpayStoreProvisioner>.Instance);
        return await provisioner.ProvisionAsync(developerId, key, "corr-" + Guid.NewGuid().ToString("N"), Ct);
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

    private Task<long> CountAsync(Guid developerId) =>
        PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString, $"SELECT count(*) FROM onchain_payout_stores WHERE developer_id = '{developerId:D}'");

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>The store endpoints provisioning uses, shaped as BTCPay 2.5.1 answers them.</summary>
    private sealed class StubStores : HttpMessageHandler
    {
        public ConcurrentDictionary<string, Store> Stores { get; } = new(StringComparer.Ordinal);

        public ConcurrentQueue<string> Requests { get; } = new();

        public int KeyWrites { get; private set; }

        public string? Tamper { get; set; }

        public sealed record Store(string Id, string Name, string? Scheme);

        public string AddStore(string name, string? scheme)
        {
            var id = "store" + Guid.NewGuid().ToString("N")[..12];
            Stores[id] = new Store(id, name, scheme);
            return id;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("token provisioning-key", request.Headers.Authorization?.ToString());
            var path = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue($"{request.Method} {request.RequestUri.AbsolutePath}");
            return (request.Method.Method, path) switch
            {
                ("GET", ["api", "v1", "stores"]) => Json("[" + string.Join(",", Stores.Values.Select(StoreJson)) + "]"),
                ("POST", ["api", "v1", "stores"]) => Json(StoreJson(Stores[AddStore(Field(body!, "name"), null)])),
                ("GET", ["api", "v1", "stores", var id]) => Json(StoreJson(Stores[id])),
                ("GET", ["api", "v1", "stores", var id, "payment-methods"]) => Json(MethodsJson(Stores[id])),
                ("PUT", ["api", "v1", "stores", var id, "payment-methods", "BTC-CHAIN"]) => SetKey(id, body!),
                ("GET", ["api", "v1", "stores", var id, "payment-methods", "BTC-CHAIN", "wallet", "preview"]) => Json(PreviewJson(Stores[id])),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"code":"not-found","message":"Not found"}""", Encoding.UTF8, "application/json") },
            };
        }

        private HttpResponseMessage SetKey(string id, string body)
        {
            KeyWrites++;
            Stores[id] = Stores[id] with { Scheme = Field(body, "config", "derivationScheme") };
            return Json("""{"enabled":true,"paymentMethodId":"BTC-CHAIN"}""");
        }

        private string StoreJson(Store store) =>
            $$"""{"id":"{{store.Id}}","name":"{{store.Name}}","speedPolicy":"{{(Tamper == "high-speed" ? "HighSpeed" : "MediumSpeed")}}"}""";

        private string MethodsJson(Store store)
        {
            if (store.Scheme is null)
            {
                return "[]";
            }

            var hot = Tamper == "hot-wallet" ? "true" : "false";
            var onChain = "{\"enabled\":true,\"paymentMethodId\":\"BTC-CHAIN\",\"config\":{\"isHotWallet\":" + hot + ",\"accountDerivation\":\"" + store.Scheme + "\"}}";
            return Tamper == "lightning"
                ? "[" + onChain + ",{\"enabled\":true,\"paymentMethodId\":\"BTC-LN\",\"config\":{}}]"
                : "[" + onChain + "]";
        }

        private string PreviewJson(Store store)
        {
            var scheme = store.Scheme!;
            var account = ExtPubKey.Parse(scheme.Replace("-[taproot]", "", StringComparison.Ordinal), NBitcoin.Network.RegTest);
            var addresses = Enumerable.Range(0, 10).Select(i =>
            {
                var address = account.Derive(0).Derive((uint)(Tamper == "preview" && i == 7 ? 8 : i)).PubKey.GetAddress(ScriptPubKeyType.Segwit, NBitcoin.Network.RegTest);
                return $$"""{"keyPath":"0/{{i}}","address":"{{address}}","index":{{i}}}""";
            });
            return """{"addresses":[""" + string.Join(",", addresses) + "]}";
        }

        // The Greenfield client's property casing isn't BTCPay's own; look fields up ignoring case.
        private static string Field(string json, params string[] path)
        {
            JsonNode node = JsonNode.Parse(json)!;
            foreach (var name in path)
            {
                node = node.AsObject().Single(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value!;
            }

            return node.GetValue<string>();
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
