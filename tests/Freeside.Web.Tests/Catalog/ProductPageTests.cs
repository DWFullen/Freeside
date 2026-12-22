using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;

namespace Freeside.Web.Tests.Catalog;

/// <summary>Product pages at /{dev}/{title} (#70): each pricing mode in both units, the age gate, versions, and when buying is off.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class ProductPageTests(AuthServices services)
{
    // The fake rate is 100,000 USD/BTC: $5.00 is 5,000 sats.
    private static readonly Dictionary<string, string?> _fakes = new() { ["Payments:RateAdapter"] = "Fake" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string[]> Prices => new()
    {
        { "fixed-usd", ["$5.00", "about 5,000 sats", "Buy"] },
        { "fixed-sats", ["21,000 sats", "about $21.00", "Buy"] },
        { "pwyw", ["Pay what you want, from", "$2.00", "about 2,000 sats", "Suggested:", "$10.00", "about 10,000 sats"] },
        { "free", ["Free", "Add to library"] },
    };

    [Theory]
    [MemberData(nameof(Prices))]
    public async Task Each_pricing_mode_shows_both_units_and_the_buy_link(string mode, string[] expected)
    {
        var price = mode switch
        {
            "fixed-usd" => TitlePrice.Fixed(PriceAmount.Usd(500)),
            "fixed-sats" => TitlePrice.Fixed(PriceAmount.InSats(21_000)),
            "pwyw" => TitlePrice.PayWhatYouWant(PriceAmount.Usd(200), PriceAmount.Usd(1_000)),
            _ => TitlePrice.Free,
        };
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, price);

        var html = await GetAsync(seeded);

        foreach (var text in expected)
        {
            Assert.Contains(text, html, StringComparison.Ordinal);
        }

        Assert.Contains($"href=\"/checkout/{seeded.DeveloperSlug}/{seeded.Slug}\"", html, StringComparison.Ordinal);
        Assert.Contains("Refundable within 30 days", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_shows_the_store_page_and_each_version_with_its_changelog()
    {
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, seeded);
        await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.0.0");
        await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Windows, "1.0.0");
        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            var title = db.Titles.Single(t => t.Id == titleId);
            title.UpdateStorePage(title.Name, "Short.", "A **long** night. <img src=x onerror=alert(1)>", "Any *CPU*", ["violence"], DateTimeOffset.UtcNow);
            db.TitleVersions.Add(new TitleVersion(titleId, "1.0.0", "First *release*.", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(Ct);
        }

        var html = await GetAsync(seeded);

        Assert.Contains("<strong>long</strong>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
        Assert.Contains("<em>CPU</em>", html, StringComparison.Ordinal);
        Assert.Contains("Content: violence", html, StringComparison.Ordinal);
        Assert.Contains("1.0.0", html, StringComparison.Ordinal);
        Assert.Contains("Windows, Linux", html, StringComparison.Ordinal);
        Assert.Contains("<em>release</em>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mature_title_sends_unconfirmed_viewers_to_the_age_gate_including_at_checkout()
    {
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            db.Titles.Single(t => t.DeveloperId == seeded.DeveloperId).Classify(ContentClassification.Mature, adultTitlesOpen: false, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }

        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var path = $"/{seeded.DeveloperSlug}/{seeded.Slug}";

        using var product = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        using var checkout = await client.GetAsync(seeded.StartPage, Ct);

        Assert.Equal(HttpStatusCode.Redirect, product.StatusCode);
        Assert.Equal("/age?returnUrl=" + Uri.EscapeDataString(path), product.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, checkout.StatusCode);
        Assert.StartsWith("/age?returnUrl=", checkout.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_paused_developers_title_shows_without_a_buy_link_and_a_delisted_one_is_gone()
    {
        var paused = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        var delisted = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            db.Developers.Single(d => d.Id == paused.DeveloperId).Pause(DateTimeOffset.UtcNow);
            db.Titles.Single(t => t.DeveloperId == delisted.DeveloperId).Delist(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }

        var html = await GetAsync(paused);
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        using var gone = await client.GetAsync(new Uri($"/{delisted.DeveloperSlug}/{delisted.Slug}", UriKind.Relative), Ct);

        Assert.Contains("data-testid=\"not-for-sale\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"buy\"", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    private async Task<string> GetAsync(CheckoutSeed.SeededTitle seeded)
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        return await client.GetStringAsync(new Uri($"/{seeded.DeveloperSlug}/{seeded.Slug}", UriKind.Relative), Ct);
    }
}
