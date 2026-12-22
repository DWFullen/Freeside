using System.Net;
using Freeside.Core.Catalog;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Tax;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Tax;

/// <summary>
/// Sales per buyer state for nexus thresholds (#116): paid orders only, by declared state, alerts
/// once per level. The database is shared, so no other test may buy from WY or VT.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class SalesTaxReportTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Paid_orders_count_under_the_declared_state_and_each_threshold_level_alerts_once()
    {
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?>
        {
            ["Payments:Strike:Adapter"] = "Fake",
            ["Payments:RateAdapter"] = "Fake",
            ["Payments:PayoutPlanAdapter"] = "Fake",
            ["Tax:Thresholds:WY:SalesUsdMinor"] = "2000",
            ["Tax:Thresholds:VT:Transactions"] = "4",
        });

        await BuyAsync(factory, "WY", 500, pay: true);
        await BuyAsync(factory, "WY", 700, pay: true);
        await BuyAsync(factory, "WY", 900, pay: false);
        await BuyAsync(factory, "VT", 500, pay: true);

        using var scope = factory.Services.CreateScope();
        var report = scope.ServiceProvider.GetRequiredService<SalesTaxReport>();
        var year = await report.ForYearAsync(DateTimeOffset.UtcNow.Year, Ct);
        var wy = Assert.Single(year, s => s.State == "WY");
        Assert.Equal((2, 1_200L, 0L), (wy.Orders, wy.GrossUsdMinor, wy.RefundedUsdMinor));

        // WY: $12 of $20 is 60%, so the 50% level. VT: 1 of 4 orders is 25%, below every level.
        var alerts = await report.CheckAsync(Ct);
        Assert.Equal([50], alerts.Where(a => a.State == "WY").Select(a => a.Percent));
        Assert.DoesNotContain(alerts, a => a.State == "VT");
        Assert.DoesNotContain(await report.CheckAsync(Ct), a => a.State == "WY");

        await BuyAsync(factory, "WY", 900, pay: true);
        Assert.Equal([75, 90, 100], (await report.CheckAsync(Ct)).Where(a => a.State == "WY").Select(a => a.Percent));
    }

    private async Task BuyAsync(AuthWebFactory factory, string state, long cents, bool pay)
    {
        using var client = factory.CreateClient();
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(cents));
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UsState"] = state,
            ["Zip"] = "82001",
            ["__RequestVerificationToken"] = token,
        }))
        using (var started = await client.PostAsync(title.StartPage, form, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        }

        if (!pay)
        {
            return;
        }

        var invoice = await CheckoutSeed.LatestInvoiceAsync(services.AppConnectionString, title.DeveloperId);
        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().Settle(invoice);
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(invoice, "test", null, Ct);
    }
}
