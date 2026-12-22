using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Catalog;

/// <summary>The developer's title pages (#68): create, edit the store page and price, and nobody else's.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class TitlePagesTests(AuthServices services)
{
    private static readonly Uri _list = new("/developer/titles", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_creates_a_title_then_sets_its_store_page_and_price()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        await SignedIn.DeveloperAsync(services, account);
        var slug = "game-" + Guid.NewGuid().ToString("N")[..8];

        using var created = await PostAsync(client, _list, _list, ("Name", "Night Shift"), ("Slug", slug));
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        var page = created.Headers.Location!;

        using (var saved = await PostAsync(client, page, new Uri(page + "?handler=StorePage", UriKind.Relative),
            ("Store.Name", "Night Shift"), ("Store.Summary", "Keep the lights on."), ("Store.Description", "Long *night*."), ("Store.Descriptors", "horror")))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        }

        using (var priced = await PostAsync(client, page, new Uri(page + "?handler=Price", UriKind.Relative),
            ("PriceInput.Kind", "PayWhatYouWant"), ("PriceInput.Unit", "UsdCents"), ("PriceInput.Amount", "2.50"), ("PriceInput.Suggested", "9.99")))
        {
            Assert.Equal(HttpStatusCode.Redirect, priced.StatusCode);
        }

        await using var db = PostgresFixture.CreateContext(services.Postgres.AppConnectionString);
        var title = db.Titles.Single(t => t.Slug == slug);
        Assert.Equal("Keep the lights on.", title.Summary);
        Assert.Equal(TitlePrice.PayWhatYouWant(PriceAmount.Usd(250), PriceAmount.Usd(999)), title.Price);

        var html = await client.GetStringAsync(page, Ct);
        Assert.Contains("value=\"2.50\"", html, StringComparison.Ordinal);
        Assert.Contains("Night Shift", await client.GetStringAsync(_list, Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.50", "start at")]
    [InlineData("1.234", "in dollars")]
    [InlineData("abc", "in dollars")]
    public async Task Bad_prices_are_explained_and_not_saved(string amount, string message)
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        await SignedIn.DeveloperAsync(services, account);
        using var created = await PostAsync(client, _list, _list, ("Name", "Cheap"), ("Slug", "cheap-" + Guid.NewGuid().ToString("N")[..8]));
        var page = created.Headers.Location!;

        using var priced = await PostAsync(client, page, new Uri(page + "?handler=Price", UriKind.Relative),
            ("PriceInput.Kind", "Fixed"), ("PriceInput.Unit", "UsdCents"), ("PriceInput.Amount", amount));

        Assert.Equal(HttpStatusCode.OK, priced.StatusCode);
        Assert.Contains(message, await priced.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_developers_title_page_is_not_found()
    {
        await using var factory = new AuthWebFactory(services);
        using var owner = factory.CreateClient();
        await SignedIn.DeveloperAsync(services, await SignedIn.AccountAsync(services, owner));
        using var created = await PostAsync(owner, _list, _list, ("Name", "Private"), ("Slug", "private-" + Guid.NewGuid().ToString("N")[..8]));
        var page = created.Headers.Location!;

        using var other = factory.CreateClient();
        await SignedIn.DeveloperAsync(services, await SignedIn.AccountAsync(services, other));

        using var response = await other.GetAsync(page, Ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var post = await PostAsync(other, _list, new Uri(page + "?handler=Delist", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Uri tokenPage, Uri target, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, tokenPage);
        var values = fields.ToDictionary(f => f.Name, f => f.Value);
        values["__RequestVerificationToken"] = token;
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(target, form, Ct);
    }
}
