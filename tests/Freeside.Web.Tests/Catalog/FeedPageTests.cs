using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;

namespace Freeside.Web.Tests.Catalog;

/// <summary>The main page and /browse (#71).</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class FeedPageTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_main_page_and_a_tag_page_list_the_title_with_links()
    {
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        var tag = "t" + Guid.NewGuid().ToString("N")[..10];
        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            db.Titles.Single(t => t.DeveloperId == seeded.DeveloperId).SetTags([tag], DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }

        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var browse = await client.GetStringAsync(new Uri("/browse?tag=" + tag.ToUpperInvariant(), UriKind.Relative), Ct);
        var updated = await client.GetStringAsync(new Uri("/browse?sort=updated&tag=" + tag, UriKind.Relative), Ct);

        Assert.Contains("New releases", home, StringComparison.Ordinal);
        Assert.Contains($"href=\"/{seeded.DeveloperSlug}/{seeded.Slug}\"", browse, StringComparison.Ordinal);
        Assert.Contains($"href=\"/browse?tag={tag}\"", browse, StringComparison.Ordinal);
        Assert.Contains("Recently updated: " + tag, updated, StringComparison.Ordinal);
        Assert.DoesNotContain(seeded.Name, updated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_malformed_tag_is_a_404()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/browse?tag=%3Cscript%3E", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
