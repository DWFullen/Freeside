using System.Net;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task Registering_a_key_or_submitting_settings_needs_a_fresh_passkey_step_up()
    {
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?> { ["Payouts:Signed:Host"] = "freesidegames.example" });
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        var developer = await SignedIn.DeveloperAsync(services, account);

        using (var key = await PostAsync(client, "Key", ("LocalPart", "_"), ("PubKey", new string('a', 64))))
        {
            Assert.Contains(Pages.Developer.Payouts.IndexModel.StepUpRequired, WebUtility.HtmlDecode(await key.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        using (var submit = await PostAsync(client, "Submit", ("PayloadJson", "{}"), ("EventJson", "{}")))
        {
            Assert.Contains(Pages.Developer.Payouts.IndexModel.StepUpRequired, WebUtility.HtmlDecode(await submit.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        Assert.Equal(0L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, $"SELECT count(*) FROM payout_bindings WHERE developer_id = '{developer}'"));
        Assert.Contains("data-passkey=\"get\"", await client.GetStringAsync(_page, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_step_up_proof_is_bound_to_the_account()
    {
        await using var factory = new AuthWebFactory(services);
        var stepUp = factory.Services.GetRequiredService<Freeside.Web.Accounts.PasskeyStepUp>();
        var account = Guid.NewGuid();
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Headers.Cookie = $"{Freeside.Web.Accounts.PasskeyStepUp.CookieName}={stepUp.Mint(account)}";

        Assert.True(stepUp.IsFresh(context, account));
        Assert.False(stepUp.IsFresh(context, Guid.NewGuid()));
        Assert.False(stepUp.IsFresh(new Microsoft.AspNetCore.Http.DefaultHttpContext(), account));
    }

    [Fact]
    public async Task The_cancel_link_shows_the_change_before_cancelling_and_refuses_forged_links()
    {
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?> { ["Payouts:Signed:Host"] = "freesidegames.example" });
        using var client = factory.CreateClient();
        var protector = Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.CreateProtector(factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), "Freeside.Payouts.CancelChange.v1");
        var token = Microsoft.AspNetCore.DataProtection.DataProtectionCommonExtensions.Protect(protector, $"{Guid.NewGuid():N}.{new string('b', 64)}");

        Assert.Contains("data-testid=\"invalid\"", await client.GetStringAsync(new Uri("/payouts/cancel?t=forged", UriKind.Relative), Ct), StringComparison.Ordinal);
        var page = new Uri($"/payouts/cancel?t={Uri.EscapeDataString(token)}", UriKind.Relative);
        var shown = await client.GetStringAsync(page, Ct);
        Assert.Contains("Cancel the change", shown, StringComparison.Ordinal);

        var antiforgery = await LoginLinkTests.AntiforgeryTokenAsync(client, page);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["t"] = token, ["__RequestVerificationToken"] = antiforgery });
        using var posted = await client.PostAsync(new Uri("/payouts/cancel", UriKind.Relative), form, Ct);
        Assert.Contains("data-testid=\"nothing\"", await posted.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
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
