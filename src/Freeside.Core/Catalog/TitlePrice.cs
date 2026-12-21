using System.Globalization;
using Freeside.Core.Monetary;

namespace Freeside.Core.Catalog;

public enum PriceKind
{
    /// <summary>No payment and no fee; claiming it grants the entitlement (project.md §4.3).</summary>
    Free = 1,

    Fixed = 2,

    /// <summary>The buyer chooses, at or above the developer's floor.</summary>
    PayWhatYouWant = 3,
}

/// <summary>What a developer prices in (project.md §4.3: USD or sats, buyers see both).</summary>
public enum PriceUnit
{
    UsdCents = 1,
    Sats = 2,
}

/// <summary>A non-negative whole amount in US cents or satoshis (AGENTS.md §2, invariant 5).</summary>
public readonly record struct PriceAmount
{
    public PriceAmount(PriceUnit unit, long value)
    {
        if (!Enum.IsDefined(unit))
        {
            throw new ArgumentOutOfRangeException(nameof(unit), unit, "Unknown price unit.");
        }

        if (value < 0 || (unit == PriceUnit.Sats && value > Sats.MaxValue))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "A price must be between zero and 21 million BTC.");
        }

        Unit = unit;
        Value = value;
    }

    public PriceUnit Unit { get; }

    public long Value { get; }

    public static PriceAmount Usd(long cents) => new(PriceUnit.UsdCents, cents);

    public static PriceAmount InSats(long sats) => new(PriceUnit.Sats, sats);

    public override string ToString() => Unit == PriceUnit.UsdCents
        ? new Money(Value, Currency.Usd).ToString()
        : Value.ToString(CultureInfo.InvariantCulture) + " sat";
}

/// <summary>
/// A title's price (project.md §4.3, D10): free, fixed, or pay-what-you-want with a floor and a
/// suggested price. A USD price below $1 is rejected here; a sats price is checked against $1 when
/// the invoice is created, at the invoice's rate (<see cref="PricingRules.Quote"/>).
/// </summary>
public sealed record TitlePrice
{
    private TitlePrice(PriceKind kind, PriceAmount? amount, PriceAmount? suggested)
    {
        Kind = kind;
        Amount = amount;
        Suggested = suggested;
    }

    public PriceKind Kind { get; }

    /// <summary>The price (<see cref="PriceKind.Fixed"/>) or the floor (<see cref="PriceKind.PayWhatYouWant"/>). Null when free.</summary>
    public PriceAmount? Amount { get; }

    /// <summary>The suggested price for pay-what-you-want. Same unit as the floor, and at least the floor.</summary>
    public PriceAmount? Suggested { get; }

    public PriceUnit? Unit => Amount?.Unit;

    public static TitlePrice Free { get; } = new(PriceKind.Free, null, null);

    public static TitlePrice Fixed(PriceAmount price)
    {
        RequirePaidMinimum(price, nameof(price));
        return new TitlePrice(PriceKind.Fixed, price, null);
    }

    public static TitlePrice PayWhatYouWant(PriceAmount floor, PriceAmount suggested)
    {
        RequirePaidMinimum(floor, nameof(floor));
        if (suggested.Unit != floor.Unit)
        {
            throw new ArgumentException("The suggested price must be in the same unit as the floor.", nameof(suggested));
        }

        if (suggested.Value < floor.Value)
        {
            throw new ArgumentException("The suggested price can't be below the floor.", nameof(suggested));
        }

        return new TitlePrice(PriceKind.PayWhatYouWant, floor, suggested);
    }

    /// <summary>Rebuilds a stored price, applying the same checks as when it was set.</summary>
    public static TitlePrice From(PriceKind kind, PriceAmount? amount, PriceAmount? suggested) => kind switch
    {
        PriceKind.Free when amount is null && suggested is null => Free,
        PriceKind.Fixed when amount is { } a && suggested is null => Fixed(a),
        PriceKind.PayWhatYouWant when amount is { } floor && suggested is { } s => PayWhatYouWant(floor, s),
        _ => throw new ArgumentException($"Not a valid {kind} price."),
    };

    public override string ToString() => Kind switch
    {
        PriceKind.Free => "free",
        PriceKind.Fixed => Amount!.Value.ToString(),
        _ => $"pay what you want, from {Amount} (suggested {Suggested})",
    };

    // Sats can only be compared with $1 at a rate, so that check waits for the invoice.
    private static void RequirePaidMinimum(PriceAmount amount, string name)
    {
        if (amount.Value == 0)
        {
            throw new ArgumentException("A paid price must be more than zero; use a free title instead.", name);
        }

        if (amount.Unit == PriceUnit.UsdCents && amount.Value < PricingRules.MinimumPaidUsdCents)
        {
            throw new ArgumentException($"Paid titles start at {PricingRules.MinimumPaid}.", name);
        }
    }
}
