using System.Net;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Policies;

/// <summary>The public policy pages (#129, #130) render the versioned text in docs/policies.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class PolicyPageTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("ownership", "at least 90 days")]
    [InlineData("ownership", "permanent right to download it and keep the files")]
    [InlineData("privacy", "There are no ads, trackers or analytics on any page")]
    [InlineData("content-standards", "What the store carries is set by law and by this document, and by nothing else")]
    public async Task Each_policy_page_shows_its_text(string slug, string text)
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var html = await client.GetStringAsync(new Uri($"/policies/{slug}", UriKind.Relative), Ct);

        Assert.Contains("data-testid=\"policy\"", html, StringComparison.Ordinal);
        Assert.Contains(text, html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"../", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/policies/ownership\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_policy_is_a_404()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/policies/..%2Fsecrets", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
