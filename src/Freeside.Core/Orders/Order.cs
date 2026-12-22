using Freeside.Core.Monetary;

namespace Freeside.Core.Orders;

/// <summary>
/// One purchase from one developer (project.md §4.5): the buyer pays that developer directly, so
/// an order never spans developers (P1). Its amounts, rate and fee terms are locked when it is
/// created (AGENTS.md §4.3, project.md §4.4). Payment state comes only from the rail.
/// </summary>
public sealed class Order
{
    public const int MaxCorrelationIdLength = 128;
    public const int MaxReviewReasonLength = 64;
    public const int MaxInvoiceKeyLength = 200;

    private Order()
    {
        HolderId = "";
        Rate = "";
        RateSource = "";
        BuyerUsState = "";
        BuyerZip = "";
        CorrelationId = "";
    }

    private Order(Guid id, Guid developerId, EntitlementHolder holder, Money usd, MilliSats amount, ExchangeRate rate, int feeBps, Money fee,
        bool reserveFee, string buyerUsState, string buyerZip, string correlationId, DateTimeOffset now)
    {
        Id = id;
        DeveloperId = developerId;
        HolderKind = holder.Kind;
        HolderId = holder.Id;
        State = OrderStateMachine.Initial;
        UsdMinor = usd.MinorUnits;
        AmountMsat = amount.Value;
        Rate = rate.Rate;
        RateSource = rate.Source;
        RateAsOf = rate.AsOf;
        FeeBps = feeBps;
        FeeMinor = fee.MinorUnits;
        FeeReservation = reserveFee ? FeeReservation.Held : FeeReservation.None;
        BuyerUsState = buyerUsState;
        BuyerZip = buyerZip;
        CorrelationId = correlationId;
        CreatedAt = UpdatedAt = now;
    }

    /// <summary>
    /// A new order for <paramref name="lines"/>, all from one developer and all locked at the same
    /// rate. The fee is <paramref name="feeBps"/> of the USD value, rounded down (project.md §4.4).
    /// </summary>
    public static (Order Order, IReadOnlyList<OrderLine> Lines) Create(
        Guid id,
        Guid developerId,
        EntitlementHolder holder,
        IReadOnlyList<(Guid TitleId, Catalog.PriceQuote Quote)> lines,
        int feeBps,
        bool reserveFee,
        string buyerUsState,
        string buyerZip,
        string correlationId,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(lines);
        if (id == Guid.Empty || developerId == Guid.Empty)
        {
            throw new ArgumentException("An order needs an ID and a developer.");
        }

        if (lines.Count == 0)
        {
            throw new ArgumentException("An order needs at least one line.", nameof(lines));
        }

        var rate = lines[0].Quote.Rate;
        if (lines.Any(l => l.Quote.Rate != rate))
        {
            throw new ArgumentException("Every line of an order is locked at the same rate.", nameof(lines));
        }

        if (lines.Select(l => l.TitleId).Distinct().Count() != lines.Count)
        {
            throw new ArgumentException("A title appears on an order once.", nameof(lines));
        }

        if (feeBps is < 0 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(feeBps), feeBps, "The fee is between 0 and 10,000 basis points.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        if (correlationId.Length > MaxCorrelationIdLength)
        {
            throw new ArgumentException("The correlation ID is too long.", nameof(correlationId));
        }

        if (now.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Times are UTC.", nameof(now));
        }

        var usd = lines.Aggregate(new Money(0, Currency.Usd), (sum, l) => sum.Add(l.Quote.Usd));
        var amount = new MilliSats(lines.Aggregate(0L, (sum, l) => checked(sum + l.Quote.Amount.Value)));
        var fee = Fees.FeeAccount.FeeFor(usd, feeBps);
        var order = new Order(id, developerId, holder, usd, amount, rate, feeBps, fee, reserveFee,
            UsLocations.RequireState(buyerUsState), UsLocations.RequireZip(buyerZip), correlationId, now);
        var orderLines = lines.Select(l => new OrderLine(Guid.NewGuid(), id, l.TitleId, l.Quote.Usd, l.Quote.Amount)).ToList();
        return (order, orderLines);
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    public HolderKind HolderKind { get; private set; }

    public string HolderId { get; private set; }

    public EntitlementHolder Holder => EntitlementHolder.From(HolderKind, HolderId);

    public OrderState State { get; private set; }

    public bool OverPaid { get; private set; }

    /// <summary>Frozen for manual review (AGENTS.md §2, invariant 15). Only an operator clears it.</summary>
    public bool NeedsReview { get; private set; }

    public string? ReviewReason { get; private set; }

    public bool EntitlementsGranted { get; private set; }

    /// <summary>The order's USD value, excluding tax: the fee base (project.md §4.4).</summary>
    public long UsdMinor { get; private set; }

    public Money Usd => new(UsdMinor, Currency.Usd);

    /// <summary>What the buyer pays, locked at <see cref="Rate"/>.</summary>
    public long AmountMsat { get; private set; }

    public MilliSats Amount => new(AmountMsat);

    /// <summary>The locked BTC/USD rate as a decimal string, with its source and time (AGENTS.md §4.3).</summary>
    public string Rate { get; private set; }

    public string RateSource { get; private set; }

    public DateTimeOffset RateAsOf { get; private set; }

    /// <summary>The revenue share in basis points when the order was made (project.md D1: 1200).</summary>
    public int FeeBps { get; private set; }

    public long FeeMinor { get; private set; }

    public Money Fee => new(FeeMinor, Currency.Usd);

    public FeeReservation FeeReservation { get; private set; }

    /// <summary>The buyer's declared US state, for tax sourcing and the US-only rule (project.md §3.3, P5).</summary>
    public string BuyerUsState { get; private set; }

    public string BuyerZip { get; private set; }

    /// <summary>
    /// IP geolocation evidence (#97; project.md §6, buyer geo-evidence): the country and region the
    /// buyer's address mapped to, and which locator said so. The IP address itself is never stored
    /// (AGENTS.md §4.10, invariant 10). Null country: unknown (no locator, Tor, a private address).
    /// </summary>
    public string? GeoCountry { get; private set; }

    public string? GeoRegion { get; private set; }

    public string? GeoSource { get; private set; }

    public void RecordGeoEvidence(GeoEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (GeoSource is not null)
        {
            throw new InvalidOperationException("Geo evidence is recorded once, when the order is created.");
        }

        GeoCountry = evidence.Country;
        GeoRegion = evidence.Region;
        GeoSource = evidence.Source;
    }

    /// <summary>The rail invoice that paid the order, as <c>rail:externalId</c>.</summary>
    public string? PaidByInvoice { get; private set; }

    public string CorrelationId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public OrderSnapshot Snapshot() => new(Id, State, NeedsReview, EntitlementsGranted, FeeReservation);

    /// <summary>The order reference given to rails (<see cref="Payments.PaymentRequestSpec.OrderRef"/>): opaque, no buyer data.</summary>
    public string Ref => Id.ToString("N");

    public void Apply(OrderTransition transition, string? invoiceKey, DateTimeOffset now)
    {
        State = transition.Target;
        OverPaid |= transition.OverPaid;
        if (transition.NeedsReview)
        {
            NeedsReview = true;
            ReviewReason = transition.ReviewReason;
        }

        if (transition.Entitlements == EntitlementAction.Grant)
        {
            EntitlementsGranted = true;
            PaidByInvoice = invoiceKey;
            if (FeeReservation == FeeReservation.Held)
            {
                FeeReservation = FeeReservation.Consumed;
            }
        }

        if (transition.ReleaseFeeReservation)
        {
            FeeReservation = FeeReservation.Released;
        }

        UpdatedAt = now;
    }

    public void MarkOverPaid(DateTimeOffset now)
    {
        OverPaid = true;
        UpdatedAt = now;
    }

    public void ClearReview(DateTimeOffset now)
    {
        NeedsReview = false;
        ReviewReason = null;
        UpdatedAt = now;
    }

    public void MarkGranted(DateTimeOffset now)
    {
        EntitlementsGranted = true;
        if (FeeReservation == FeeReservation.Held)
        {
            FeeReservation = FeeReservation.Consumed;
        }

        UpdatedAt = now;
    }
}

/// <summary>One title on an order. Immutable.</summary>
public sealed class OrderLine
{
    public const int MaxVersionScopeLength = 32;

    /// <summary>Every build, current and future (project.md §7: owners keep every version).</summary>
    public const string AllVersions = "all";

    private OrderLine()
    {
        VersionScope = AllVersions;
    }

    public OrderLine(Guid id, Guid orderId, Guid titleId, Money usd, MilliSats amount)
    {
        if (id == Guid.Empty || orderId == Guid.Empty || titleId == Guid.Empty)
        {
            throw new ArgumentException("An order line needs an ID, an order and a title.");
        }

        ArgumentNullException.ThrowIfNull(usd);
        Id = id;
        OrderId = orderId;
        TitleId = titleId;
        UsdMinor = usd.MinorUnits;
        AmountMsat = amount.Value;
        VersionScope = AllVersions;
    }

    public Guid Id { get; }

    public Guid OrderId { get; }

    public Guid TitleId { get; }

    public long UsdMinor { get; }

    public long AmountMsat { get; }

    public string VersionScope { get; }
}
