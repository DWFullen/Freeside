using System.Net;
using Freeside.Core.Monetary;
using Freeside.Infrastructure.Fees;
using Freeside.Web.Tests.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Fees;

/// <summary>The monthly fee statement page and its CSV (#115), and the funding help page.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class FeeStatementPageTests(AuthServices services)
{
    private static readonly Dictionary<string, string?> _settings = new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task This_months_statement_lists_the_ledger_rows_and_downloads_as_CSV()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var developerId = await SignedIn.DeveloperAsync(services, accountId);
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<FeeAccounts>().CreditTopUpAsync(developerId, Guid.NewGuid(), new Money(2_500, Currency.Usd), "test", null, "corr", Ct);
        }

        var html = await client.GetStringAsync(new Uri("/developer/fees/statement", UriKind.Relative), Ct);
        using var csv = await client.GetAsync(new Uri($"/developer/fees/statement?month={DateTime.UtcNow:yyyy-MM}&format=csv", UriKind.Relative), Ct);
        var text = await csv.Content.ReadAsStringAsync(Ct);
        using var future = await client.GetAsync(new Uri($"/developer/fees/statement?month={DateTime.UtcNow.AddMonths(2):yyyy-MM}", UriKind.Relative), Ct);

        Assert.Contains("data-testid=\"opening\">$0.00", html, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"closing\">$25.00", html, StringComparison.Ordinal);
        Assert.Contains("Prepaid top-up", html, StringComparison.Ordinal);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        Assert.Contains(",fee.pool-topped-up,$25.00,$25.00,", text, StringComparison.Ordinal);
        Assert.Contains("closing_balance,,$25.00", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, future.StatusCode);
    }

    [Fact]
    public async Task The_funding_page_is_information_only()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync(new Uri("/help/funding", UriKind.Relative), Ct);

        Assert.Contains("Bitcoin-Backed Line of Credit", html, StringComparison.Ordinal);
        Assert.Contains("no referral fee", html, StringComparison.Ordinal);
    }
}
