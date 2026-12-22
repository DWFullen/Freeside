using System.Text.Json;
using Freeside.Core.Catalog;
using Freeside.Core.Monetary;
using Freeside.Core.Orders;
using Freeside.Core.Payments;

namespace Freeside.Core.Tests.Orders;

/// <summary>Orders lock amounts, rate and fee terms (AGENTS.md §4.3, project.md §4.4); entitlements need settlement proof.</summary>
public sealed class OrderModelTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly ExchangeRate _rate = new("100000", Currency.Usd, "test", _now);
    private static readonly EntitlementHolder _holder = EntitlementHolder.ForAccount(Guid.NewGuid());

    [Fact]
    public void An_order_sums_its_lines_and_locks_a_fee_rounded_down()
    {
        var (order, lines) = Create([Quote(999), Quote(1_001)], feeBps: 1200);

        Assert.Equal(new Money(2_000, Currency.Usd), order.Usd);
        Assert.Equal(new Money(240, Currency.Usd), order.Fee);
        Assert.Equal(lines.Sum(l => l.AmountMsat), order.AmountMsat);
        Assert.Equal(("100000", "test"), (order.Rate, order.RateSource));
        Assert.Equal(OrderState.AwaitingPayment, order.State);
        Assert.All(lines, l => Assert.Equal(OrderLine.AllVersions, l.VersionScope));

        // 12% of $1.99 is 23.88 cents: the developer is charged 23.
        Assert.Equal(23, Create([Quote(199)], feeBps: 1200).Order.FeeMinor);
    }

    [Fact]
    public void Every_line_is_locked_at_the_same_rate()
    {
        var other = new ExchangeRate("90000", Currency.Usd, "test", _now);
        var lines = new List<(Guid, PriceQuote)> { (Guid.NewGuid(), Quote(500)), (Guid.NewGuid(), PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(500)), null, other)) };

        Assert.Throws<ArgumentException>(() => Order.Create(Guid.NewGuid(), Guid.NewGuid(), _holder, lines, 1200, false, "TX", "78701", "corr", _now));
    }

    [Fact]
    public void A_title_is_on_an_order_once()
    {
        var title = Guid.NewGuid();
        var lines = new List<(Guid, PriceQuote)> { (title, Quote(500)), (title, Quote(500)) };

        Assert.Throws<ArgumentException>(() => Order.Create(Guid.NewGuid(), Guid.NewGuid(), _holder, lines, 1200, false, "TX", "78701", "corr", _now));
    }

    [Theory]
    [InlineData("tx", "78701")]
    [InlineData("PR", "00901")]
    [InlineData("ON", "78701")]
    [InlineData("TX", "7870")]
    [InlineData("TX", "78701-1234")]
    public void The_buyer_declares_a_us_state_and_five_digit_zip(string state, string zip) =>
        Assert.Throws<ArgumentException>(() => Order.Create(Guid.NewGuid(), Guid.NewGuid(), _holder, [(Guid.NewGuid(), Quote(500))], 1200, false, state, zip, "corr", _now));

    [Fact]
    public void Holders_carry_no_raw_token()
    {
        Assert.Throws<ArgumentException>(() => EntitlementHolder.ForClaimTokenHash("not-a-hash"));
        var guest = EntitlementHolder.ForClaimTokenHash(new string('a', 64));
        Assert.Equal(guest, EntitlementHolder.From(HolderKind.ClaimToken, guest.Id));
        Assert.Equal(_holder, EntitlementHolder.From(HolderKind.Account, _holder.Id));
        Assert.NotEqual(_holder.Id, _holder.ReceiptHash());
    }

    [Fact]
    public void An_entitlement_needs_settlement_proof_for_its_own_order()
    {
        var (order, lines) = Create([Quote(500)]);
        var (other, _) = Create([Quote(500)]);
        var proof = OrderStateMachine.Decide(other.Snapshot(), new PaymentDecision(PaymentState.Confirming, PaymentState.Paid, false, null)).Proof!;

        Assert.Throws<InvalidOperationException>(() => Entitlement.Grant(order, lines[0], proof, _now));
    }

    [Fact]
    public void Entitlements_freeze_unfreeze_and_revoke_for_good()
    {
        var (order, lines) = Create([Quote(500)]);
        var proof = OrderStateMachine.Decide(order.Snapshot(), new PaymentDecision(PaymentState.Confirming, PaymentState.Paid, false, null)).Proof!;
        var entitlement = Entitlement.Grant(order, lines[0], proof, _now);

        Assert.Equal((EntitlementStatus.Active, order.Holder), (entitlement.Status, entitlement.Holder));
        Assert.True(entitlement.Freeze(_now));
        Assert.False(entitlement.Freeze(_now));
        Assert.True(entitlement.Unfreeze(_now));
        Assert.False(entitlement.Unfreeze(_now));
        Assert.True(entitlement.Revoke(_now));
        Assert.False(entitlement.Unfreeze(_now));
        Assert.False(entitlement.Freeze(_now));
        Assert.Equal(EntitlementStatus.Revoked, entitlement.Status);
    }

    [Fact]
    public void A_receipt_names_the_order_titles_and_a_holder_hash()
    {
        var (order, lines) = Create([Quote(500), Quote(700)]);

        var names = lines.ToDictionary(l => l.TitleId, l => "Title " + l.TitleId.ToString("N")[..4]);
        var receipt = Receipt.Issue(order, lines, "Studio", names, _now);

        using var json = JsonDocument.Parse(receipt.Payload);
        var root = json.RootElement;
        Assert.Equal(Receipt.Version, root.GetProperty("v").GetInt32());
        Assert.Equal(order.Id.ToString("D"), root.GetProperty("order").GetString());
        Assert.Equal(order.Holder.ReceiptHash(), root.GetProperty("holder").GetString());
        Assert.Equal(2, root.GetProperty("lines").GetArrayLength());
        Assert.Equal(1_200, root.GetProperty("usd_minor").GetInt64());
        Assert.Equal("2026-12-21T12:00:00.0000000Z", root.GetProperty("issued_at").GetString());
        Assert.DoesNotContain(order.HolderId, receipt.Payload, StringComparison.Ordinal);
        Assert.Equal("Studio", root.GetProperty("developer_name").GetString());
        Assert.All(root.GetProperty("lines").EnumerateArray(), l => Assert.StartsWith("Title ", l.GetProperty("name").GetString(), StringComparison.Ordinal));

        receipt.Sign("h.p.s", "kid", _now);
        Assert.Throws<InvalidOperationException>(() => receipt.Sign("h.p.s", "kid", _now));
    }

    private static PriceQuote Quote(long cents) => PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(cents)), null, _rate);

    [Fact]
    public void Geo_evidence_is_recorded_once()
    {
        var (order, _) = Create([Quote(500)]);
        order.RecordGeoEvidence(new GeoEvidence("fake", "US", "TX"));

        Assert.Equal("US", order.GeoCountry);
        Assert.Equal("TX", order.GeoRegion);
        Assert.Equal("fake", order.GeoSource);
        Assert.Throws<InvalidOperationException>(() => order.RecordGeoEvidence(GeoEvidence.Unknown("fake")));
    }

    private static (Order Order, IReadOnlyList<OrderLine> Lines) Create(PriceQuote[] quotes, int feeBps = 1200) =>
        Order.Create(Guid.NewGuid(), Guid.NewGuid(), _holder, quotes.Select(q => (Guid.NewGuid(), q)).ToList(), feeBps, false, "TX", "78701", "corr", _now);
}
