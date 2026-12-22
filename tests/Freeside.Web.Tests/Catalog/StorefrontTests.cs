using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Catalog;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;

namespace Freeside.Web.Tests.Catalog;

/// <summary>Storefronts at /{dev-slug} (#69): branding, visible titles, paused and closed developers, reserved words.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class StorefrontTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_storefront_shows_branding_and_only_titles_on_sale()
    {
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        var delisted = await AddTitleAsync(seeded.DeveloperId, t => t.Delist(DateTimeOffset.UtcNow));
        var mature = await AddTitleAsync(seeded.DeveloperId, t => t.Classify(ContentClassification.Mature, adultTitlesOpen: false, DateTimeOffset.UtcNow));
        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            var front = new Storefront(seeded.DeveloperId, DateTimeOffset.UtcNow);
            front.Update("Small games, made slowly.", "We make **games**. [Site](https://example.com) [bad](javascript:alert(1)) ![logo](https://cdn.example/logo.png) <script>x()</script>", "#ff8800", DateTimeOffset.UtcNow);
            db.Storefronts.Add(front);
            await db.SaveChangesAsync(Ct);
        }

        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var html = await client.GetStringAsync(new Uri("/" + seeded.DeveloperSlug, UriKind.Relative), Ct);

        Assert.Contains(seeded.Name, html, StringComparison.Ordinal);
        Assert.Contains($"href=\"/{seeded.DeveloperSlug}/{seeded.Slug}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(delisted, html, StringComparison.Ordinal);
        Assert.DoesNotContain(mature, html, StringComparison.Ordinal);
        Assert.Contains("Small games, made slowly.", html, StringComparison.Ordinal);
        Assert.Contains("<strong>games</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://example.com\" rel=\"nofollow noopener noreferrer ugc\">Site</a>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("cdn.example", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"paused\"", html, StringComparison.Ordinal);

        var css = await client.GetStringAsync(new Uri($"/{seeded.DeveloperSlug}/theme.css", UriKind.Relative), Ct);
        Assert.Equal(":root { --accent: #ff8800; }\n", css);
    }

    [Fact]
    public async Task A_paused_storefront_keeps_its_titles_and_says_purchase_is_off()
    {
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        await SetDeveloperAsync(seeded.DeveloperId, d => d.Pause(DateTimeOffset.UtcNow));

        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var html = await client.GetStringAsync(new Uri("/" + seeded.DeveloperSlug, UriKind.Relative), Ct);

        Assert.Contains(seeded.Name, html, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"paused\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/library")]
    [InlineData("/developer")]
    [InlineData("/webhooks")]
    [InlineData("/no-such-studio")]
    [InlineData("/Not_A_Slug")]
    public async Task Reserved_unknown_and_invalid_slugs_are_not_storefronts(string path)
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.DoesNotContain("data-testid=\"storefront\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_closed_developer_has_no_storefront()
    {
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        await SetDeveloperAsync(seeded.DeveloperId, d => d.Close(DateTimeOffset.UtcNow));

        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/" + seeded.DeveloperSlug, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_developer_edits_their_storefront_and_a_bad_colour_is_refused()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        await SignedIn.DeveloperAsync(services, account);
        var page = new Uri("/developer/storefront", UriKind.Relative);

        using (var bad = await PostAsync(client, page, ("Tagline", "Hi"), ("About", ""), ("AccentColor", "red")))
        {
            Assert.Contains("role=\"alert\"", await bad.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var good = await PostAsync(client, page, ("Tagline", "Hi there"), ("About", "About *us*"), ("AccentColor", "#00AA11")))
        {
            Assert.Contains("Saved.", await good.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        var developerId = db.Developers.Single(d => d.AccountId == account).Id;
        var front = db.Storefronts.Single(s => s.DeveloperId == developerId);
        Assert.Equal("Hi there", front.Tagline);
        Assert.Equal("#00aa11", front.AccentColor);
    }

    [Fact]
    public void Markdown_keeps_link_text_and_drops_unsafe_parts()
    {
        var html = SafeMarkdown.Render("[click](javascript:alert(1)) <http://ok.example> <data:text/html,x> [ref][r]\n\n[r]: vbscript:x").ToString()!;

        Assert.Contains("click", html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"data:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("vbscript", html, StringComparison.Ordinal);
        Assert.Contains("href=\"http://ok.example\"", html, StringComparison.Ordinal);
    }

    private async Task<string> AddTitleAsync(Guid developerId, Action<Title> change)
    {
        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var name = "Other " + Guid.NewGuid().ToString("N")[..8];
        var title = new Title(Guid.NewGuid(), developerId, "t-" + Guid.NewGuid().ToString("N")[..10], name, now);
        title.SetPrice(TitlePrice.Free, now);
        title.List(adultTitlesOpen: false, now);
        change(title);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return name;
    }

    private async Task SetDeveloperAsync(Guid id, Action<Developer> change)
    {
        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        change(db.Developers.Single(d => d.Id == id));
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Uri page, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, page);
        var values = fields.ToDictionary(f => f.Name, f => f.Value);
        values["__RequestVerificationToken"] = token;
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(page, form, Ct);
    }
}
