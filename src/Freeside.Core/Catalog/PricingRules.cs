using Freeside.Core.Monetary;

namespace Freeside.Core.Catalog;

/// <summary>
/// What a buyer pays for a paid title, locked at the invoice's rate (AGENTS.md §4.3). Both amounts
/// come from the same exact conversion, so the fee and the $1 minimum are checked against what is
/// actually charged.
/// </summary>
/// <param name="Usd">The sale's USD value: the fee base (project.md §4.4) and the $1 check.</param>
/// <param name="Amount">What the buyer is asked to pay, in whole satoshis so every rail can take it.</param>
/// <param name="Rate">The locked BTC/USD rate, with its source and time.</param>
public sealed record PriceQuote(Money Usd, MilliSats Amount, ExchangeRate Rate);

/// <summary>The price rules of project.md §4.3 and D10.</summary>
public static class PricingRules
{
    public const long MinimumPaidUsdCents = 100;

    /// <summary>Paid titles start at $1, checked in USD when the invoice is created.</summary>
    public static Money MinimumPaid { get; } = new(MinimumPaidUsdCents, Currency.Usd);

    /// <summary>
    /// Locks the amount for one copy of a paid title. <paramref name="offer"/> is the buyer's
    /// amount for pay-what-you-want, in the floor's unit, and must be null otherwise. Throws
    /// <see cref="PriceRejectedException"/> when the result would be under $1 or under the floor.
    /// </summary>
    /// <remarks>
    /// USD → sats rounds up, to a whole satoshi, so the developer never receives less than the
    /// price. Sats → USD rounds down, so the $1 check and the fee never count value the buyer
    /// didn't pay.
    /// </remarks>
    public static PriceQuote Quote(TitlePrice price, PriceAmount? offer, ExchangeRate usdRate)
    {
        ArgumentNullException.ThrowIfNull(price);
        ArgumentNullException.ThrowIfNull(usdRate);
        if (usdRate.Quote != Currency.Usd)
        {
            throw new ArgumentException("Prices are locked at a BTC/USD rate.", nameof(usdRate));
        }

        var charged = price.Kind switch
        {
            PriceKind.Free => throw new PriceRejectedException("A free title has no invoice."),
            PriceKind.Fixed when offer is not null => throw new PriceRejectedException("A fixed-price title takes no offer."),
            PriceKind.Fixed => price.Amount!.Value,
            _ => Offer(price, offer),
        };

        var quote = charged.Unit == PriceUnit.UsdCents
            ? FromUsd(new Money(charged.Value, Currency.Usd), usdRate)
            : FromSats(new Sats(charged.Value), usdRate);

        if (quote.Usd.MinorUnits < MinimumPaidUsdCents)
        {
            throw new PriceRejectedException($"{charged} is {quote.Usd} at {usdRate.Rate} USD/BTC; paid titles start at {MinimumPaid}.");
        }

        return quote;
    }

    private static PriceAmount Offer(TitlePrice price, PriceAmount? offer)
    {
        if (offer is not { } amount)
        {
            throw new PriceRejectedException("Pay-what-you-want needs the buyer's amount.");
        }

        var floor = price.Amount!.Value;
        if (amount.Unit != floor.Unit)
        {
            throw new PriceRejectedException("The buyer's amount must be in the same unit as the floor.");
        }

        return amount.Value >= floor.Value ? amount : throw new PriceRejectedException($"{amount} is below the floor of {floor}.");
    }

    /// <summary>A USD amount in whole sats at <paramref name="rate"/>, rounded up: what the payer is asked for.</summary>
    public static PriceQuote QuoteUsd(Money usd, ExchangeRate rate)
    {
        ArgumentNullException.ThrowIfNull(usd);
        ArgumentNullException.ThrowIfNull(rate);
        return FromUsd(usd, rate);
    }

    private static PriceQuote FromUsd(Money usd, ExchangeRate rate)
    {
        var msat = MoneyConverter.ToMilliSats(usd, rate, RoundingRule.Up).Value;
        var wholeSats = checked((msat + MilliSats.PerSat - 1) / MilliSats.PerSat * MilliSats.PerSat);
        return new PriceQuote(usd, new MilliSats(wholeSats), rate);
    }

    private static PriceQuote FromSats(Sats sats, ExchangeRate rate)
    {
        var msat = sats.ToMilliSats();
        return new PriceQuote(MoneyConverter.ToMoney(msat, rate, RoundingRule.Down), msat, rate);
    }
}

/// <summary>A price that can't be charged: under $1, under the floor, or the wrong shape for the title.</summary>
public sealed class PriceRejectedException : Exception
{
    public PriceRejectedException()
    {
    }

    public PriceRejectedException(string message)
        : base(message)
    {
    }

    public PriceRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
