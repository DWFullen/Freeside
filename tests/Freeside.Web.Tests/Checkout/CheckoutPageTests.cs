using System.Net;
using Freeside.Core.Catalog;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Checkout;

/// <summary>
/// Checkout (#91): the buyer pays from one QR, the order never appears in a URL, status comes
/// from the server, and a checkout that can't go ahead says so with nothing left open.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class CheckoutPageTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> _fakes = new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
        ["Payments:PayoutPlanAdapter"] = "Fake",
    };

    [Fact]
    public async Task The_start_page_shows_the_title_and_price_and_an_unknown_title_is_404()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();

        var html = WebUtility.HtmlDecode(await client.GetStringAsync(title.StartPage, Ct));
        using var missing = await client.GetAsync(new Uri($"/checkout/{title.DeveloperSlug}/no-such-title", UriKind.Relative), Ct);

        Assert.Contains(title.Name, html, StringComparison.Ordinal);
        Assert.Contains("15.00 USD", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task A_guest_pays_from_one_QR_and_the_order_never_appears_in_a_url()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();

        using var started = await StartAsync(client, title, "tx", "78701");

        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        Assert.Equal("/checkout/pay", started.Headers.Location?.OriginalString);
        var cookie = Assert.Single(started.Headers.GetValues("Set-Cookie"), c => c.StartsWith("freeside-checkout=", StringComparison.Ordinal));
        Assert.Contains("path=/checkout", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);

        using var pay = await client.GetAsync(new Uri("/checkout/pay", UriKind.Relative), Ct);
        var html = await pay.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, pay.StatusCode);
        Assert.Contains("<svg", html, StringComparison.Ordinal);
        Assert.Contains("href=\"lightning:lnbcrt1fake", html, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"claim-token\"", html, StringComparison.Ordinal);
        Assert.Contains("Waiting for payment.", html, StringComparison.Ordinal);
        Assert.Equal("no-referrer", pay.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("script-src 'self'", pay.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.DoesNotContain("style=", html, StringComparison.Ordinal);

        // The claim code is shown once.
        Assert.DoesNotContain("data-testid=\"claim-token\"", await client.GetStringAsync(new Uri("/checkout/pay", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_follows_the_rail_and_the_paid_page_drops_the_QR()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        using var _ = await StartAsync(client, title, "CA", "94103");
        var invoice = await CheckoutSeed.LatestInvoiceAsync(services.AppConnectionString, title.DeveloperId);

        Assert.Contains("\"state\":\"AwaitingPayment\"", await client.GetStringAsync(new Uri("/checkout/status", UriKind.Relative), Ct), StringComparison.Ordinal);

        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().Settle(invoice);
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<Infrastructure.Payments.PaymentService>().RefreshAsync(invoice, "test", null, Ct);
        }

        var status = await client.GetStringAsync(new Uri("/checkout/status", UriKind.Relative), Ct);
        Assert.Contains("\"state\":\"Paid\"", status, StringComparison.Ordinal);
        Assert.Contains("\"final\":true", status, StringComparison.Ordinal);
        var html = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/checkout/pay", UriKind.Relative), Ct));
        Assert.Contains("Paid. It", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<svg", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_without_a_checkout_cookie_is_404() 
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/checkout/status", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("ZZ", "78701")]
    [InlineData("TX", "7870")]
    [InlineData("", "")]
    public async Task A_buyer_outside_the_US_is_refused_with_no_order(string state, string zip)
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();

        using var response = await StartAsync(client, title, state, zip);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("only to buyers in the US", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Equal(0, await CheckoutSeed.OrderCountAsync(services.AppConnectionString, title.DeveloperId));
    }

    [Fact]
    public async Task With_every_rail_down_the_checkout_is_refused_and_closed()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().SetUnavailable(true);

        using var response = await StartAsync(client, title, "TX", "78701");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("can't take payments right now", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Equal("CheckoutRefused", await CheckoutSeed.LatestOrderStateAsync(services.AppConnectionString, title.DeveloperId));
    }

    [Fact]
    public async Task Without_a_mandate_a_fee_past_pool_plus_grace_is_refused_and_one_inside_it_is_held()
    {
        // #112: $500 at 12% is a $60 fee, past the $50 grace allowance; $15 is a $1.80 hold.
        var big = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(50_000));
        var small = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();

        using var refused = await StartAsync(client, big, "TX", "78701");
        using var started = await StartAsync(client, small, "TX", "78701");

        Assert.Contains("can't take new sales right now", WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Equal(0, await CheckoutSeed.OrderCountAsync(services.AppConnectionString, big.DeveloperId));
        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        using var scope = factory.Services.CreateScope();
        var account = await scope.ServiceProvider.GetRequiredService<Infrastructure.Fees.FeeAccounts>().GetAsync(small.DeveloperId, Ct);
        Assert.Equal(180, account.HeldMinor);
    }

    [Fact]
    public async Task Without_a_rate_source_checkout_is_refused_before_any_order()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        ((FakeRateSource)factory.Services.GetRequiredService<IRateSource>()).Rate = null;

        using var response = await StartAsync(client, title, "TX", "78701");

        Assert.Contains("can't get a bitcoin price", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Equal(0, await CheckoutSeed.OrderCountAsync(services.AppConnectionString, title.DeveloperId));
    }

    [Fact]
    public async Task A_signed_in_buyer_gets_no_claim_code()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);

        using var _ = await StartAsync(client, title, "TX", "78701");
        var html = await client.GetStringAsync(new Uri("/checkout/pay", UriKind.Relative), Ct);

        Assert.DoesNotContain("claim-token", html, StringComparison.Ordinal);
        Assert.Equal("Account", await CheckoutSeed.LatestHolderKindAsync(services.AppConnectionString, title.DeveloperId));
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient client, CheckoutSeed.SeededTitle title, string state, string zip)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UsState"] = state,
            ["Zip"] = zip,
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(title.StartPage, form, Ct);
    }
}
