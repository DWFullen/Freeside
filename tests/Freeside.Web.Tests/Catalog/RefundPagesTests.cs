using Freeside.Core.Orders;
using Freeside.Infrastructure.Tests;
using Freeside.Infrastructure.Tests.Refunds;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Catalog;

/// <summary>Refund pages (#117): the buyer asks from their library; the developer sees the request in their queue.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class RefundPagesTests(AuthServices services)
{
    private const string _address = "bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_buyer_asks_for_a_refund_and_the_developer_sees_it_with_the_time_left()
    {
        await using var factory = new AuthWebFactory(services);
        using var developer = factory.CreateClient();
        var developerAccount = await SignedIn.AccountAsync(services, developer);
        var developerId = await SignedIn.DeveloperAsync(services, developerAccount);
        using var buyer = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, buyer);
        var purchase = await RefundSeed.PurchaseAsync(services.AppConnectionString, EntitlementHolder.ForAccount(account), DateTimeOffset.UtcNow.AddDays(-2), (developerId, developerAccount));

        var library = await buyer.GetStringAsync(new Uri("/library", UriKind.Relative), Ct);
        Assert.Contains($"/library/refund/{purchase.EntitlementId}", library, StringComparison.Ordinal);

        var page = new Uri($"/library/refund/{purchase.EntitlementId}", UriKind.Relative);
        var offer = await buyer.GetStringAsync(page, Ct);
        Assert.Contains("5,000 sats", offer, StringComparison.Ordinal);

        using (var bad = await PostAsync(buyer, page, ("Destination", "nope")))
        {
            Assert.Contains("role=\"alert\"", await bad.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var ok = await PostAsync(buyer, page, ("Destination", _address), ("Note", "Crashes on start.")))
        {
            Assert.Contains("data-testid=\"requested\"", await ok.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Contains("data-testid=\"existing\"", await buyer.GetStringAsync(page, Ct), StringComparison.Ordinal);

        var queue = await developer.GetStringAsync(new Uri("/developer/refunds", UriKind.Relative), Ct);
        Assert.Contains(_address, queue, StringComparison.Ordinal);
        Assert.Contains("Crashes on start.", queue, StringComparison.Ordinal);
        Assert.Contains("6 days", queue, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_developer_approves_and_records_the_refund_and_the_buyer_confirms_it()
    {
        await using var factory = new AuthWebFactory(services);
        using var developer = factory.CreateClient();
        var developerAccount = await SignedIn.AccountAsync(services, developer);
        var developerId = await SignedIn.DeveloperAsync(services, developerAccount);
        using var buyer = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, buyer);
        var purchase = await RefundSeed.PurchaseAsync(services.AppConnectionString, EntitlementHolder.ForAccount(account), DateTimeOffset.UtcNow.AddDays(-2), (developerId, developerAccount));
        var buyerPage = new Uri($"/library/refund/{purchase.EntitlementId}", UriKind.Relative);
        using (await PostAsync(buyer, buyerPage, ("Destination", _address)))
        {
        }

        Guid requestId;
        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            requestId = db.RefundRequests.Single(r => r.EntitlementId == purchase.EntitlementId).Id;
        }

        using (var approved = await PostAsync(developer, new Uri($"/developer/refunds?handler=Approve&id={requestId}", UriKind.Relative)))
        {
            Assert.Contains("Approved.", await approved.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Contains("data-testid=\"frozen\"", await buyer.GetStringAsync(new Uri("/library", UriKind.Relative), Ct), StringComparison.Ordinal);

        var tx = NBitcoin.Network.RegTest.CreateTransaction();
        tx.Inputs.Add(new NBitcoin.OutPoint(NBitcoin.uint256.One, 0));
        tx.Outputs.Add(new NBitcoin.TxOut(NBitcoin.Money.Satoshis(5_000), NBitcoin.BitcoinAddress.Create(_address, NBitcoin.Network.RegTest)));
        using (var sent = await PostAsync(developer, new Uri($"/developer/refunds?handler=Sent&id={requestId}", UriKind.Relative), ("Proof", tx.ToHex())))
        {
            Assert.Contains("Recorded.", await sent.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Contains(tx.GetHash().ToString(), await buyer.GetStringAsync(buyerPage, Ct), StringComparison.Ordinal);
        using (var received = await PostAsync(buyer, new Uri($"/library/refund/{purchase.EntitlementId}?handler=Received&request={requestId}", UriKind.Relative)))
        {
            Assert.Contains("Completed", await received.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.DoesNotContain($"/library/refund/{purchase.EntitlementId}", await buyer.GetStringAsync(new Uri("/library", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_buyers_purchase_is_a_404()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var purchase = await RefundSeed.PurchaseAsync(services.AppConnectionString, EntitlementHolder.ForAccount(Guid.NewGuid()), DateTimeOffset.UtcNow.AddDays(-1));

        using var response = await client.GetAsync(new Uri($"/library/refund/{purchase.EntitlementId}", UriKind.Relative), Ct);

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_developer_offers_a_longer_window_within_limits()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        await SignedIn.DeveloperAsync(services, account);
        var page = new Uri("/developer/storefront?handler=RefundWindow", UriKind.Relative);

        using (var tooShort = await PostAsync(client, page, ("RefundWindowDays", "7")))
        {
            Assert.Contains("role=\"alert\"", await tooShort.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var ok = await PostAsync(client, page, ("RefundWindowDays", "60")))
        {
            Assert.Contains("Saved.", await ok.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        Assert.Equal(60, db.Developers.Single(d => d.AccountId == account).RefundWindowDays);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Uri page, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri(page.OriginalString.Split('?')[0], UriKind.Relative));
        var values = fields.ToDictionary(f => f.Name, f => f.Value);
        values["__RequestVerificationToken"] = token;
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(page, form, Ct);
    }
}
