using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Fees;

/// <summary>
/// The developer's fee account page (#109, #110): the balance, each title's listing fee, paying it
/// into the platform's own account, and listing only once it's paid.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class FeeAccountPageTests(AuthServices services)
{
    private const string _page = "/developer/fees";

    private static readonly Dictionary<string, string?> _settings = new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
        ["Platform:Payments:StrikeAccount"] = "freeside",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_title_cannot_be_listed_before_its_fee_and_paying_shows_a_request_to_the_platform()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var developerId = await SignedIn.DeveloperAsync(services, accountId);
        var titleId = await SeedTitleAsync(developerId);

        var html = await client.GetStringAsync(new Uri(_page, UriKind.Relative), Ct);
        Assert.Contains("Not paid", html, StringComparison.Ordinal);
        Assert.Contains("0.00 USD", html, StringComparison.Ordinal);

        using (var list = await PostAsync(client, "List", titleId))
        {
            Assert.Equal(HttpStatusCode.BadRequest, list.StatusCode);
            Assert.Contains("listing fee first", await list.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using var pay = await PostAsync(client, "ListingFee", titleId);
        Assert.Equal(HttpStatusCode.Redirect, pay.StatusCode);
        var paymentPage = await client.GetStringAsync(pay.Headers.Location, Ct);

        Assert.Contains("Listing fee: 100.00 USD", paymentPage, StringComparison.Ordinal);
        Assert.Contains("lnbcrt1fake", paymentPage, StringComparison.Ordinal);
        Assert.Contains("<svg", paymentPage, StringComparison.Ordinal);
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM rail_invoices WHERE account = 'freeside' AND order_ref LIKE 'platform-%' AND order_ref IN (SELECT 'platform-' || replace(id::text, '-', '') FROM platform_payments WHERE developer_id = '{developerId}')"));
    }

    [Fact]
    public async Task Another_developers_payment_is_not_shown()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        await SignedIn.DeveloperAsync(services, accountId);

        var html = await client.GetStringAsync(new Uri($"{_page}?payment={Guid.NewGuid()}", UriKind.Relative), Ct);

        Assert.DoesNotContain("platform-payment", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_balance_alert_link_prefills_the_top_up_and_one_tap_makes_the_request()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        await SignedIn.DeveloperAsync(services, accountId);
        var link = Pages.Developer.Fees.IndexModel.TopUpLink(new Uri("https://freesidegames.com"), 4_950);
        Assert.Equal("https://freesidegames.com/developer/fees?topup=50#top-up", link);

        var html = await client.GetStringAsync(new Uri("/developer/fees?topup=50", UriKind.Relative), Ct);
        Assert.Contains("value=\"50\"", html, StringComparison.Ordinal);

        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri(_page, UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["TopUpDollars"] = "50", ["__RequestVerificationToken"] = token });
        using var response = await client.PostAsync(new Uri($"{_page}?handler=TopUp", UriKind.Relative), form, Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var paymentPage = await client.GetStringAsync(response.Headers.Location, Ct);
        Assert.Contains("Top-up: 50.00 USD", paymentPage, StringComparison.Ordinal);
        Assert.Contains("lnbcrt1fake", paymentPage, StringComparison.Ordinal);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, Guid title)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri(_page, UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });
        return await client.PostAsync(new Uri($"{_page}?handler={handler}&title={title}", UriKind.Relative), form, Ct);
    }

    private async Task<Guid> SeedTitleAsync(Guid developerId)
    {
        await using var db = PostgresFixture.CreateContext(services.Postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var title = new Title(Guid.NewGuid(), developerId, "game-" + Guid.NewGuid().ToString("N")[..8], "Fee Game", now);
        title.SetPrice(TitlePrice.Fixed(PriceAmount.Usd(1_500)), now);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return title.Id;
    }
}
