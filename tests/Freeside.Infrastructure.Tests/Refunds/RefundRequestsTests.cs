using Freeside.Core.Bitcoin;
using Freeside.Core.Catalog;
using Freeside.Core.Orders;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Refunds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Refunds;

/// <summary>Buyer refund requests (#117): windows, abuse controls, destinations, one live request per purchase.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class RefundRequestsTests(PostgresFixture postgres)
{
    // A regtest address and Lightning Address the buyer controls.
    private const string _address = "bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080";

    private static readonly DateTimeOffset _now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, RefundPolicy.FloorDays, RefundEligibility.Floor)]
    [InlineData(29, RefundPolicy.FloorDays, RefundEligibility.Floor)]
    [InlineData(31, RefundPolicy.FloorDays, null)]
    [InlineData(31, 60, RefundEligibility.DeveloperWindow)]
    [InlineData(61, 60, null)]
    public async Task The_window_is_the_floor_or_the_developers_longer_one(int daysAgo, int developerWindow, RefundEligibility? expected)
    {
        var holder = EntitlementHolder.ForAccount(Guid.NewGuid());
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString, developerWindow);
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-daysAgo), developer);

        var offer = await With(r => r.OfferAsync([holder], purchase.EntitlementId, Ct));

        Assert.NotNull(offer);
        Assert.Equal(expected, offer.Eligibility);
        Assert.Equal(expected is null, offer.Refusal is not null);
        Assert.Equal(5_000_000, offer.AmountMsat);
    }

    [Fact]
    public async Task A_request_records_the_destination_and_the_sla_and_writes_the_ledger()
    {
        var holder = EntitlementHolder.ForAccount(Guid.NewGuid());
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-3));

        var request = await With(r => r.RequestAsync([holder], purchase.EntitlementId, "  " + _address.ToUpperInvariant() + " ", "Didn't run on my machine.", Ct));

        Assert.Equal((RefundStatus.Requested, RefundEligibility.Floor, RefundDestinationKind.OnchainAddress, _address), (request.Status, request.Eligibility, request.DestinationKind, request.Destination));
        Assert.Equal(_now + RefundRequest.Sla, request.DueAt);
        Assert.Equal(5_000_000, request.AmountMsat);
        Assert.Equal(60, request.FeeMinor);
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var entry = db.LedgerEntries.Single(e => e.SubjectType == "refund" && e.SubjectId == request.Id.ToString("D"));
        Assert.Equal("refund.requested", entry.EntryType);
        Assert.DoesNotContain(_address, entry.Reason!, StringComparison.OrdinalIgnoreCase);

        var again = await Assert.ThrowsAsync<RefundRefusedException>(() => With(r => r.RequestAsync([holder], purchase.EntitlementId, _address, null, Ct)));
        Assert.Contains("already", again.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1BoatSLRHtKNngkdXEeobR76b53LETtpyT")] // mainnet, on a regtest site
    [InlineData("not an address")]
    [InlineData("bad@")]
    [InlineData("lnbc1notaninvoice")]
    public async Task A_destination_is_required_and_must_be_usable(string destination)
    {
        var holder = EntitlementHolder.ForAccount(Guid.NewGuid());
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-1));

        await Assert.ThrowsAsync<RefundRefusedException>(() => With(r => r.RequestAsync([holder], purchase.EntitlementId, destination, null, Ct)));
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        Assert.False(db.RefundRequests.Any(r => r.EntitlementId == purchase.EntitlementId));
    }

    [Fact]
    public async Task A_lightning_address_is_accepted()
    {
        var holder = EntitlementHolder.ForAccount(Guid.NewGuid());
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-1));

        var request = await With(r => r.RequestAsync([holder], purchase.EntitlementId, "lightning:Buyer@Wallet.Example", null, Ct));

        Assert.Equal((RefundDestinationKind.LightningAddress, "buyer@wallet.example"), (request.DestinationKind, request.Destination));
    }

    [Fact]
    public async Task Someone_elses_purchase_is_not_found()
    {
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, EntitlementHolder.ForAccount(Guid.NewGuid()), _now.AddDays(-1));

        Assert.Null(await With(r => r.OfferAsync([EntitlementHolder.ForAccount(Guid.NewGuid())], purchase.EntitlementId, Ct)));
    }

    [Fact]
    public async Task The_fourth_refund_in_90_days_is_at_the_developers_discretion()
    {
        var holder = EntitlementHolder.ForAccount(Guid.NewGuid());
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        var purchases = new List<RefundSeed.Purchase>();
        for (var i = 0; i < 16; i++)
        {
            purchases.Add(await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-1), developer));
        }

        var eligibilities = new List<RefundEligibility>();
        foreach (var purchase in purchases.Take(4))
        {
            eligibilities.Add((await With(r => r.RequestAsync([holder], purchase.EntitlementId, _address, null, Ct))).Eligibility);
        }

        Assert.Equal([RefundEligibility.Floor, RefundEligibility.Floor, RefundEligibility.Floor, RefundEligibility.Discretionary], eligibilities);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(0, 1, true)]
    [InlineData(2, 3, true)] // under 4 purchases the rate isn't used
    [InlineData(3, 20, false)] // a fourth refund
    [InlineData(0, 4, true)] // 1 of 4 = 25%
    [InlineData(1, 4, false)] // 2 of 4 = 50%
    [InlineData(1, 8, true)] // 2 of 8 = 25%
    [InlineData(2, 8, false)] // 3 of 8 = 37.5%
    public void Good_standing(int refunds, int purchases, bool expected) =>
        Assert.Equal(expected, RefundPolicy.InGoodStanding(refunds, purchases));

    private async Task<T> With<T>(Func<RefundRequests, Task<T>> act)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var time = new TestClock(_now);
        var service = new RefundRequests(db, new EfUnitOfWork(db), new EfLedgerWriter(db), Options.Create(new BitcoinOptions { Network = "regtest" }), time);
        return await act(service);
    }
}
