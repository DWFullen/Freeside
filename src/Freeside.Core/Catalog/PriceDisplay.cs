using System.Globalization;
using Freeside.Core.Monetary;

namespace Freeside.Core.Catalog;

/// <summary>One amount as the buyer sees it: in the unit the developer set, and converted to the other.</summary>
/// <param name="Set">The amount as the developer priced it, for example "5.00 USD" or "21000 sat".</param>
/// <param name="Converted">The other unit at <paramref name="Rate"/>, or null when no rate is available.</param>
public sealed record DisplayedAmount(string Set, string? Converted, ExchangeRate? Rate);

/// <summary>
/// Prices on store pages in both USD and sats (#70; project.md §4.3). Rounding happens only here and
/// follows checkout's rule (<see cref="PricingRules.Quote"/>), so the page never promises less than
/// the invoice asks: USD → sats rounds <b>up</b> to a whole satoshi; sats → USD rounds <b>down</b> to
/// a cent. The converted figure is an estimate; the invoice locks the real one.
/// </summary>
public static class PriceDisplay
{
    public static DisplayedAmount Show(PriceAmount amount, ExchangeRate? usdRate)
    {
        if (usdRate is not null && usdRate.Quote != Currency.Usd)
        {
            throw new ArgumentException("Prices are shown at a BTC/USD rate.", nameof(usdRate));
        }

        if (amount.Unit == PriceUnit.UsdCents)
        {
            var usd = new Money(amount.Value, Currency.Usd);
            var sats = usdRate is null ? (Sats?)null : MoneyConverter.ToMilliSats(usd, usdRate, RoundingRule.Up).ToSats(RoundingRule.Up);
            return new DisplayedAmount(Dollars(usd), sats is { } s ? Satoshis(s.Value) : null, usdRate);
        }

        var msat = new Sats(amount.Value).ToMilliSats();
        var dollars = usdRate is null ? null : MoneyConverter.ToMoney(msat, usdRate, RoundingRule.Down);
        return new DisplayedAmount(Satoshis(amount.Value), dollars is null ? null : Dollars(dollars), usdRate);
    }

    /// <summary>"$1,234.50".</summary>
    public static string Dollars(Money usd)
    {
        ArgumentNullException.ThrowIfNull(usd);
        var cents = (long)usd.MinorUnits;
        var sign = cents < 0 ? "-" : "";
        cents = Math.Abs(cents);
        return string.Create(CultureInfo.InvariantCulture, $"{sign}${cents / 100:N0}.{cents % 100:D2}");
    }

    /// <summary>"21,000 sats".</summary>
    public static string Satoshis(long sats) =>
        string.Create(CultureInfo.InvariantCulture, $"{sats:N0} {(sats == 1 ? "sat" : "sats")}");
}
