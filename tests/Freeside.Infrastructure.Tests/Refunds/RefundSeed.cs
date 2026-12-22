using Freeside.Core.Catalog;
using Freeside.Core.Monetary;
using Freeside.Core.Orders;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Accounts;

namespace Freeside.Infrastructure.Tests.Refunds;

/// <summary>Paid purchases written straight to the database, for refund tests.</summary>
public static class RefundSeed
{
    public sealed record Purchase(Guid DeveloperId, Guid DeveloperAccountId, Guid TitleId, Guid OrderId, Guid EntitlementId, EntitlementHolder Holder);

    public static async Task<(Guid DeveloperId, Guid AccountId)> DeveloperAsync(string connectionString, int refundWindowDays = RefundPolicy.FloorDays)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        var now = DateTimeOffset.UtcNow;
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
        if (refundWindowDays != RefundPolicy.FloorDays)
        {
            developer.SetRefundWindow(refundWindowDays, now);
        }

        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync();
        return (developer.Id, user.Id);
    }

    /// <summary>A $5.00 purchase (5,000 sats at 100,000 USD/BTC) made at <paramref name="purchasedAt"/>.</summary>
    public static async Task<Purchase> PurchaseAsync(string connectionString, EntitlementHolder holder, DateTimeOffset purchasedAt, (Guid DeveloperId, Guid AccountId)? developer = null)
    {
        var (developerId, accountId) = developer ?? await DeveloperAsync(connectionString);
        await using var db = PostgresFixture.CreateContext(connectionString);
        var title = new Title(Guid.NewGuid(), developerId, "r-" + Guid.NewGuid().ToString("N")[..10], "Refundable " + Guid.NewGuid().ToString("N")[..6], purchasedAt);
        title.SetPrice(TitlePrice.Fixed(PriceAmount.Usd(500)), purchasedAt);
        title.List(adultTitlesOpen: false, purchasedAt);
        db.Titles.Add(title);

        var rate = new ExchangeRate("100000", Currency.Usd, "test", purchasedAt.ToUniversalTime());
        var quote = PricingRules.Quote(title.Price!, null, rate);
        var (order, lines) = Order.Create(Guid.NewGuid(), developerId, holder, [(title.Id, quote)], 1200, false, "TX", "78701", "seed-" + Guid.NewGuid().ToString("N")[..8], purchasedAt);
        var transition = OrderStateMachine.Decide(order.Snapshot(), new PaymentDecision(PaymentState.Confirming, PaymentState.Paid, false, null));
        order.Apply(transition, "fake:seed:" + order.Ref, purchasedAt);
        var entitlement = Entitlement.Grant(order, lines[0], transition.Proof!, purchasedAt);
        order.MarkGranted(purchasedAt);
        db.Orders.Add(order);
        db.OrderLines.AddRange(lines);
        db.Entitlements.Add(entitlement);

        // The rows OrderService writes, so ledger-derived figures (#74) see the sale.
        db.LedgerEntries.Add(new Core.Ledger.LedgerEntry
        {
            OccurredAt = purchasedAt, EntryType = "order.created", SubjectType = "order", SubjectId = order.Id.ToString("D"),
            NextState = nameof(OrderState.AwaitingPayment), Amount = order.Amount, FiatAmount = order.Usd, Source = "checkout", Actor = "system", CorrelationId = order.CorrelationId,
        });
        db.LedgerEntries.Add(new Core.Ledger.LedgerEntry
        {
            OccurredAt = purchasedAt, EntryType = "order.state", SubjectType = "order", SubjectId = order.Id.ToString("D"),
            PreviousState = nameof(OrderState.Confirming), NextState = order.State.ToString(), Source = "test", Actor = "system", CorrelationId = order.CorrelationId,
        });
        await db.SaveChangesAsync();
        return new Purchase(developerId, accountId, title.Id, order.Id, entitlement.Id, holder);
    }
}
