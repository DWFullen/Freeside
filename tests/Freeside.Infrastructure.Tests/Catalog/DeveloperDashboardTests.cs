using Freeside.Core.Bitcoin;
using Freeside.Core.Orders;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Refunds;
using Freeside.Infrastructure.Tests.Refunds;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Catalog;

/// <summary>The developer dashboard (#74): totals from the ledger, order lookup without PII, only the developer's own.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class DeveloperDashboardTests(PostgresFixture postgres)
{
    private const string _address = "bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080";

    private static readonly DateTimeOffset _now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Totals_follow_the_ledger_and_the_period_and_subtract_completed_refunds()
    {
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        var holder = EntitlementHolder.ForAccount(Guid.NewGuid());
        var recent = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-3), developer);
        var refunded = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-2), developer);
        await RefundSeed.PurchaseAsync(postgres.AppConnectionString, holder, _now.AddDays(-100), developer);
        await RefundAsync(developer.AccountId, holder, refunded.EntitlementId);

        var month = await With(d => d.SalesAsync(developer.DeveloperId, SalesPeriod.Last30Days, Ct));
        var all = await With(d => d.SalesAsync(developer.DeveloperId, SalesPeriod.AllTime, Ct));

        // Each seeded purchase is its own title at $5.00 / 5,000 sats.
        Assert.Equal(2, month.Sum(s => s.Sales));
        Assert.Equal(1_000, month.Sum(s => s.UsdMinor));
        Assert.Equal(10_000_000, month.Sum(s => s.AmountMsat));
        Assert.Equal(1, month.Sum(s => s.Refunds));
        Assert.Equal(500, month.Sum(s => s.NetUsdMinor));
        Assert.Equal(3, all.Sum(s => s.Sales));
        Assert.Equal(1_000, all.Sum(s => s.NetUsdMinor));
        Assert.Contains(month, s => s.TitleId == recent.TitleId && s.Refunds == 0);
    }

    [Fact]
    public async Task Order_lookup_shows_no_buyer_identity_and_only_the_developers_own_orders()
    {
        var developer = await RefundSeed.DeveloperAsync(postgres.AppConnectionString);
        var buyer = Guid.NewGuid();
        var purchase = await RefundSeed.PurchaseAsync(postgres.AppConnectionString, EntitlementHolder.ForAccount(buyer), _now.AddDays(-1), developer);

        var view = await With(d => d.OrderAsync(developer.DeveloperId, purchase.OrderId, Ct));
        var other = await With(d => d.OrderAsync(Guid.NewGuid(), purchase.OrderId, Ct));

        Assert.NotNull(view);
        Assert.Null(other);
        Assert.Equal((OrderState.Paid, 500L, "TX", false), (view.State, view.UsdMinor, view.BuyerUsState, view.GuestBuyer));
        Assert.NotNull(view.PaidAt);
        Assert.DoesNotContain(buyer.ToString(), view.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("78701", view.ToString(), StringComparison.Ordinal);
    }

    private async Task RefundAsync(Guid developerAccount, EntitlementHolder holder, Guid entitlementId)
    {
        var clock = new TestClock(_now);
        var bitcoin = Options.Create(new BitcoinOptions { Network = "regtest" });
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var ledger = new EfLedgerWriter(db);
        var request = await new RefundRequests(db, new EfUnitOfWork(db), ledger, bitcoin, clock).RequestAsync([holder], entitlementId, _address, null, Ct);
        var execution = new RefundExecution(db, new EfUnitOfWork(db), ledger, new FeeAccounts(db, ledger, clock), bitcoin, clock, NullLogger<RefundExecution>.Instance);
        await execution.ApproveAsync(developerAccount, request.Id, Ct);
        var tx = NBitcoin.Network.RegTest.CreateTransaction();
        tx.Inputs.Add(new NBitcoin.OutPoint(new NBitcoin.uint256(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), 0));
        tx.Outputs.Add(new NBitcoin.TxOut(NBitcoin.Money.Satoshis(5_000), NBitcoin.BitcoinAddress.Create(_address, NBitcoin.Network.RegTest)));
        await execution.RecordSentAsync(developerAccount, request.Id, tx.ToHex(), null, Ct);
        await execution.ConfirmReceivedAsync([holder], request.Id, Ct);
        Assert.Equal(RefundStatus.Completed, db.RefundRequests.Single(r => r.Id == request.Id).Status);
    }

    private async Task<T> With<T>(Func<DeveloperDashboard, Task<T>> act)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var ledger = new EfLedgerWriter(db);
        var clock = new TestClock(_now);
        return await act(new DeveloperDashboard(db, new FeeAccounts(db, ledger, clock), clock));
    }
}
