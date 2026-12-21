using System.Net;
using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Payouts;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using NBitcoin;

namespace Freeside.Web.Tests.Payouts;

/// <summary>
/// The developer's on-chain payout key page (#83): preview the first addresses, refuse what can't
/// be used without echoing it, and queue the store with the key encrypted.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class OnchainPayoutPageTests(AuthServices services)
{
    private const string _page = "/developer/payouts/onchain";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_account_that_is_not_a_developer_gets_404()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);

        using var response = await client.GetAsync(new Uri(_page, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Preview_shows_the_first_ten_receive_addresses_and_is_never_cached()
    {
        await using var session = await DeveloperSession.StartAsync(services);
        var client = session.Client;
        var account = new ExtKey().Derive(new KeyPath("84'/1'/0'")).Neuter();

        using var response = await PostAsync(client, "Preview", account.ToString(NBitcoin.Network.RegTest));
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var i in Enumerable.Range(0, 10))
        {
            Assert.Contains(account.Derive(0).Derive((uint)i).PubKey.GetAddress(ScriptPubKeyType.Segwit, NBitcoin.Network.RegTest).ToString(), html, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(account.Derive(0).Derive(10).PubKey.GetAddress(ScriptPubKeyType.Segwit, NBitcoin.Network.RegTest).ToString(), html, StringComparison.Ordinal);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_private_key_is_refused_and_never_written_back_into_the_page()
    {
        await using var session = await DeveloperSession.StartAsync(services);
        var client = session.Client;
        var secret = new ExtKey().Derive(new KeyPath("84'/1'/0'")).ToString(NBitcoin.Network.RegTest);

        using var response = await PostAsync(client, "Submit", secret);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("private key", html, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Submitting_queues_one_provisioning_job_with_the_key_encrypted()
    {
        await using var session = await DeveloperSession.StartAsync(services);
        var (client, developerId) = (session.Client, session.DeveloperId);
        var tpub = new ExtKey().Derive(new KeyPath("84'/1'/0'")).Neuter().ToString(NBitcoin.Network.RegTest);

        for (var i = 0; i < 2; i++)
        {
            using var response = await PostAsync(client, "Submit", tpub);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        var key = OnchainPayoutKey.Parse(tpub, BitcoinNetwork.Regtest);
        var dedupe = $"payout:onchain-store:{developerId:N}:{key.Sha256}";
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM jobs WHERE job_type = 'payouts.provision-onchain-store' AND dedupe_key = '{dedupe}'"));
        Assert.Equal(0L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM jobs WHERE payload::text LIKE '%{tpub[..20]}%'"));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, string key)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri(_page, UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Key"] = key,
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(new Uri($"{_page}?handler={handler}", UriKind.Relative), form, Ct);
    }
}
