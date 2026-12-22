using Freeside.Core.Catalog;
using Freeside.Core.Monetary;

namespace Freeside.Core.Tests.Catalog;

/// <summary>Store-page prices in both units (#70), with checkout's rounding: USD → sats up, sats → USD down.</summary>
public sealed class PriceDisplayTests
{
    private static readonly ExchangeRate _rate = new("65432.10", Currency.Usd, "test", DateTimeOffset.UnixEpoch);

    [Fact]
    public void Dollars_convert_up_to_a_whole_sat_and_match_the_invoice()
    {
        var shown = PriceDisplay.Show(PriceAmount.Usd(999), _rate);
        var invoice = PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(999)), null, _rate);

        Assert.Equal("$9.99", shown.Set);
        Assert.Equal(PriceDisplay.Satoshis(invoice.Amount.Value / MilliSats.PerSat), shown.Converted);
        Assert.Equal("15,268 sats", shown.Converted); // 9.99 / 65432.10 BTC = 15267.5… sat, rounded up
    }

    [Fact]
    public void Sats_convert_down_to_a_cent()
    {
        var shown = PriceDisplay.Show(PriceAmount.InSats(21_000), _rate);

        Assert.Equal("21,000 sats", shown.Set);
        Assert.Equal("$13.74", shown.Converted); // 13.7407… USD, rounded down
    }

    [Fact]
    public void Without_a_rate_only_the_developers_unit_is_shown()
    {
        Assert.Null(PriceDisplay.Show(PriceAmount.Usd(123_456), null).Converted);
        Assert.Equal("$1,234.56", PriceDisplay.Show(PriceAmount.Usd(123_456), null).Set);
        Assert.Equal("1 sat", PriceDisplay.Satoshis(1));
    }

    [Fact]
    public void A_rate_in_another_currency_is_refused() =>
        Assert.Throws<ArgumentException>(() => PriceDisplay.Show(PriceAmount.Usd(100), new ExchangeRate("1", Currency.FromCode("EUR"), "t", DateTimeOffset.UnixEpoch)));
}
