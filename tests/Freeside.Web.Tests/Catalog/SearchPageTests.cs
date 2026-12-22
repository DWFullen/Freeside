using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Catalog;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;

namespace Freeside.Web.Tests.Catalog;

/// <summary>The search page (#72): results, an empty query, and the per-IP rate limit.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class SearchPageTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_search_finds_the_title_and_echoes_the_query_safely()
    {
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();

        var found = await client.GetStringAsync(new Uri("/search?q=" + Uri.EscapeDataString(seeded.Name), UriKind.Relative), Ct);
        var hostile = await client.GetStringAsync(new Uri("/search?q=" + Uri.EscapeDataString("<script>x</script>"), UriKind.Relative), Ct);
        var empty = await client.GetStringAsync(new Uri("/search", UriKind.Relative), Ct);

        Assert.Contains($"href=\"/{seeded.DeveloperSlug}/{seeded.Slug}\"", found, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>x", hostile, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"no-results\"", hostile, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"no-results\"", empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Searches_are_rate_limited_per_client()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i <= CatalogWebSetup.SearchesPerMinute; i++)
        {
            using var response = await client.GetAsync(new Uri("/search?q=x" + i, UriKind.Relative), Ct);
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses[..^1], s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }
}
