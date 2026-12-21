using System.Net;
using System.Text.RegularExpressions;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Checkout;

/// <summary>
/// Free titles (#90; project.md §4.3, D10): claiming one makes an entitlement with no order, no
/// payment and no fee. Claims are idempotent, limited per account per day, and guests get a code.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed partial class FreeClaimTests(AuthServices services)
{
    private static readonly Uri _library = new("/library", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_account_claims_a_free_title_into_its_library_with_no_order_or_fee()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, TitlePrice.Free);

        using var response = await ClaimAsync(client, title);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/library", response.Headers.Location?.OriginalString);
        Assert.Contains(title.Name, await client.GetStringAsync(_library, Ct), StringComparison.Ordinal);
        Assert.Equal(0L, await CheckoutSeed.OrderCountAsync(services.AppConnectionString, title.DeveloperId));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM entitlements e JOIN titles t ON t.id = e.title_id WHERE t.developer_id = '{title.DeveloperId}' AND e.order_id IS NULL"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM ledger_entries l JOIN entitlements e ON l.subject_id = e.id::text JOIN titles t ON t.id = e.title_id WHERE t.developer_id = '{title.DeveloperId}' AND l.entry_type = 'entitlement.granted' AND l.source = 'free-claim'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM ledger_entries WHERE subject_type = 'fee-account' AND subject_id = '{title.DeveloperId}'"));
    }

    [Fact]
    public async Task Claiming_twice_keeps_one_entitlement()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, TitlePrice.Free);

        using (await ClaimAsync(client, title))
        using (var again = await ClaimAsync(client, title))
        {
            Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        }

        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM entitlements e JOIN titles t ON t.id = e.title_id WHERE t.developer_id = '{title.DeveloperId}'"));
    }

    [Fact]
    public async Task An_account_gets_a_limited_number_of_free_claims_a_day()
    {
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?> { ["Payments:FreeClaimsPerDay"] = "2" });
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);

        for (var i = 0; i < 2; i++)
        {
            using var ok = await ClaimAsync(client, await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, TitlePrice.Free));
            Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        }

        var third = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, TitlePrice.Free);
        using var refused = await ClaimAsync(client, third);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("Try again tomorrow", System.Net.WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.DoesNotContain(third.Name, await client.GetStringAsync(_library, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_guest_gets_a_claim_code_and_the_title_in_this_browsers_library()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, TitlePrice.Free);

        using var response = await ClaimAsync(client, title);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches(ClaimCode(), html);
        Assert.Contains(title.Name, await client.GetStringAsync(_library, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_paid_title_cannot_be_claimed()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));

        using var response = await ClaimAsync(client, title);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM entitlements e JOIN titles t ON t.id = e.title_id WHERE t.developer_id = '{title.DeveloperId}'"));
    }

    private Task<long> ScalarAsync(string sql) => PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, sql);

    private static async Task<HttpResponseMessage> ClaimAsync(HttpClient client, CheckoutSeed.SeededTitle title)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });
        return await client.PostAsync(new Uri(title.StartPage.OriginalString + "?handler=Claim", UriKind.Relative), form, Ct);
    }

    [GeneratedRegex("data-testid=\"claim-code\">[A-Za-z0-9_-]{43}<")]
    private static partial Regex ClaimCode();
}
