using System.Net;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using NBitcoin;

namespace Freeside.Web.Tests.Payouts;

/// <summary>The payout setup page (#76, #88): what a developer sees before and after registering a key, and a draft to sign.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class PayoutSetupPageTests(AuthServices services)
{
    private static readonly Uri _page = new("/developer/payouts", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_without_a_verified_site_is_told_to_contact_support()
    {
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?> { ["Payouts:Signed:Host"] = "freesidegames.example" });
        using var client = factory.CreateClient();
        await SignedIn.DeveloperAsync(services, await SignedIn.AccountAsync(services, client));

        var html = await client.GetStringAsync(_page, Ct);

        Assert.Contains("data-testid=\"no-site\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("asp-page-handler", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_registered_key_the_developer_drafts_a_config_for_their_signer()
    {
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?> { ["Payouts:Signed:Host"] = "freesidegames.example" });
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        var developer = await SignedIn.DeveloperAsync(services, account);
        var pubKey = Convert.ToHexStringLower(RandomUtils.GetBytes(32));
        await PostgresFixture.ScalarAsync<int>(services.Postgres.SuperuserConnectionString,
            $"INSERT INTO payout_bindings (developer_id, nip05, pub_key, approved_by, created_at, correlation_id) VALUES ('{developer}', '_@studio.example', '{pubKey}', 'onboarding', now(), 'test') RETURNING 1");

        var before = await client.GetStringAsync(_page, Ct);
        Assert.Contains("data-testid=\"binding\"", before, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"no-config\"", before, StringComparison.Ordinal);

        var xpub = new ExtKey().Derive(new KeyPath("84'/1'/0'")).Neuter().ToString(Network.RegTest);
        using var drafted = await PostAsync(client, "Draft", ("OnchainKey", xpub), ("StrikeHandle", "Studio"), ("StrikeFirst", "true"), ("Salt", new string('5', 64)));
        var html = WebUtility.HtmlDecode(await drafted.Content.ReadAsStringAsync(Ct));

        Assert.Contains("data-testid=\"draft\"", html, StringComparison.Ordinal);
        Assert.Contains("\"kind\":8811", html, StringComparison.Ordinal);
        Assert.Contains($"\"pubkey\":\"{pubKey}\"", html, StringComparison.Ordinal);
        Assert.Contains("strike", html, StringComparison.Ordinal);
        Assert.Contains("/js/nostr-payouts.js", html, StringComparison.Ordinal);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, _page);
        var values = fields.ToDictionary(f => f.Name, f => f.Value);
        values["__RequestVerificationToken"] = token;
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(new Uri($"/developer/payouts?handler={handler}", UriKind.Relative), form, Ct);
    }
}
