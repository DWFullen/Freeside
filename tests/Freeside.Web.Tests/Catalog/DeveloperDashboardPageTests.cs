using Freeside.Core.Orders;
using Freeside.Infrastructure.Tests.Refunds;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Catalog;

/// <summary>The developer dashboard page (#74): only for developers, only their own orders, no buyer identity.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class DeveloperDashboardPageTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_sees_their_sales_and_looks_up_their_own_order_only()
    {
        await using var factory = new AuthWebFactory(services);
        using var developer = factory.CreateClient();
        var developerAccount = await SignedIn.AccountAsync(services, developer);
        var developerId = await SignedIn.DeveloperAsync(services, developerAccount);
        var buyer = Guid.NewGuid();
        var mine = await RefundSeed.PurchaseAsync(services.AppConnectionString, EntitlementHolder.ForAccount(buyer), DateTimeOffset.UtcNow.AddDays(-1), (developerId, developerAccount));
        var theirs = await RefundSeed.PurchaseAsync(services.AppConnectionString, EntitlementHolder.ForAccount(Guid.NewGuid()), DateTimeOffset.UtcNow.AddDays(-1));

        var page = await developer.GetStringAsync(new Uri("/developer", UriKind.Relative), Ct);
        Assert.Contains("data-testid=\"sales\"", page, StringComparison.Ordinal);
        Assert.Contains("$5.00", page, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"fees\"", page, StringComparison.Ordinal);

        var found = await developer.GetStringAsync(new Uri($"/developer?order={mine.OrderId}", UriKind.Relative), Ct);
        Assert.Contains("data-testid=\"order\"", found, StringComparison.Ordinal);
        Assert.DoesNotContain(buyer.ToString(), found, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("78701", found, StringComparison.Ordinal);

        var other = await developer.GetStringAsync(new Uri($"/developer?order={theirs.OrderId}", UriKind.Relative), Ct);
        Assert.DoesNotContain("data-testid=\"order\"", other, StringComparison.Ordinal);
        Assert.Contains("No order of yours has that ID.", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_without_a_developer_profile_gets_not_found()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);

        using var response = await client.GetAsync(new Uri("/developer", UriKind.Relative), Ct);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }
}
