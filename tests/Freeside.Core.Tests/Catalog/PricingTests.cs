using Freeside.Core.Catalog;
using Freeside.Core.Monetary;
using FsCheck;
using FsCheck.Xunit;

namespace Freeside.Core.Tests.Catalog;

/// <summary>project.md §4.3 and D10: free titles, the $1 minimum, pay-what-you-want floors.</summary>
public sealed class PricingTests
{
    private static readonly ExchangeRate _rate = new("100000", Currency.Usd, "test", new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Free_titles_have_no_amount_and_no_invoice()
    {
        Assert.Null(TitlePrice.Free.Amount);
        Assert.Throws<PriceRejectedException>(() => PricingRules.Quote(TitlePrice.Free, null, _rate));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(99)]
    public void A_usd_price_under_one_dollar_is_rejected(long cents)
    {
        Assert.Throws<ArgumentException>(() => TitlePrice.Fixed(PriceAmount.Usd(cents)));
        Assert.Throws<ArgumentException>(() => TitlePrice.PayWhatYouWant(PriceAmount.Usd(cents), PriceAmount.Usd(500)));
    }

    [Fact]
    public void One_dollar_exactly_is_allowed_and_charged_in_whole_sats()
    {
        var quote = PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(100)), null, _rate);

        // $1 at $100,000/BTC is 1,000 sat.
        Assert.Equal(new Money(100, Currency.Usd), quote.Usd);
        Assert.Equal(new MilliSats(1_000_000), quote.Amount);
        Assert.Same(_rate, quote.Rate);
    }

    [Fact]
    public void A_sats_price_is_checked_against_one_dollar_at_the_invoice_rate()
    {
        var price = TitlePrice.Fixed(PriceAmount.InSats(999));

        // 999 sat is 99.9 cents at this rate: rounded down, under $1.
        Assert.Throws<PriceRejectedException>(() => PricingRules.Quote(price, null, _rate));

        // The same price is fine once bitcoin is worth more.
        var higher = new ExchangeRate("200000", Currency.Usd, "test", _rate.AsOf);
        Assert.Equal(new Money(199, Currency.Usd), PricingRules.Quote(price, null, higher).Usd);
    }

    [Fact]
    public void Zero_sats_is_not_a_paid_price() =>
        Assert.Throws<ArgumentException>(() => TitlePrice.Fixed(PriceAmount.InSats(0)));

    [Fact]
    public void Pay_what_you_want_needs_a_suggestion_at_or_above_the_floor_in_the_same_unit()
    {
        Assert.Throws<ArgumentException>(() => TitlePrice.PayWhatYouWant(PriceAmount.Usd(500), PriceAmount.Usd(499)));
        Assert.Throws<ArgumentException>(() => TitlePrice.PayWhatYouWant(PriceAmount.Usd(500), PriceAmount.InSats(10_000)));
        Assert.Equal(PriceKind.PayWhatYouWant, TitlePrice.PayWhatYouWant(PriceAmount.Usd(100), PriceAmount.Usd(100)).Kind);
    }

    [Fact]
    public void Pay_what_you_want_charges_the_offer_and_rejects_offers_under_the_floor()
    {
        var price = TitlePrice.PayWhatYouWant(PriceAmount.Usd(300), PriceAmount.Usd(1000));

        Assert.Equal(new Money(750, Currency.Usd), PricingRules.Quote(price, PriceAmount.Usd(750), _rate).Usd);
        Assert.Throws<PriceRejectedException>(() => PricingRules.Quote(price, PriceAmount.Usd(299), _rate));
        Assert.Throws<PriceRejectedException>(() => PricingRules.Quote(price, null, _rate));
        Assert.Throws<PriceRejectedException>(() => PricingRules.Quote(price, PriceAmount.InSats(10_000), _rate));
    }

    [Fact]
    public void A_fixed_price_takes_no_offer() =>
        Assert.Throws<PriceRejectedException>(() => PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(500)), PriceAmount.Usd(900), _rate));

    [Fact]
    public void Prices_lock_only_at_a_usd_rate()
    {
        var eur = new ExchangeRate("90000", Currency.FromCode("EUR"), "test", _rate.AsOf);
        Assert.Throws<ArgumentException>(() => PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(500)), null, eur));
    }

    [Fact]
    public void Stored_prices_are_rebuilt_with_the_same_rules()
    {
        Assert.Equal(TitlePrice.Free, TitlePrice.From(PriceKind.Free, null, null));
        Assert.Equal(TitlePrice.Fixed(PriceAmount.Usd(500)), TitlePrice.From(PriceKind.Fixed, PriceAmount.Usd(500), null));
        Assert.Throws<ArgumentException>(() => TitlePrice.From(PriceKind.Fixed, PriceAmount.Usd(50), null));
        Assert.Throws<ArgumentException>(() => TitlePrice.From(PriceKind.Free, PriceAmount.Usd(500), null));
        Assert.Throws<ArgumentException>(() => TitlePrice.From(PriceKind.PayWhatYouWant, PriceAmount.Usd(500), null));
    }

    [Property(MaxTest = 500)]
    public bool A_usd_quote_never_charges_less_than_the_price_and_never_more_than_one_sat_over(PositiveInt rawCents, PositiveInt rawRate)
    {
        var cents = 100 + (rawCents.Get % 10_000_000);
        var rate = new ExchangeRate((1 + (rawRate.Get % 10_000_000)).ToString(System.Globalization.CultureInfo.InvariantCulture), Currency.Usd, "test", _rate.AsOf);

        var quote = PricingRules.Quote(TitlePrice.Fixed(PriceAmount.Usd(cents)), null, rate);

        var exactDown = MoneyConverter.ToMilliSats(new Money(cents, Currency.Usd), rate, RoundingRule.Down).Value;
        return quote.Amount.Value % MilliSats.PerSat == 0
            && quote.Amount.Value >= exactDown
            && quote.Amount.Value - exactDown <= MilliSats.PerSat
            && quote.Usd.MinorUnits == cents;
    }

    [Property(MaxTest = 500)]
    public bool A_sats_quote_charges_exactly_the_price_and_never_overstates_its_usd_value(PositiveInt rawSats, PositiveInt rawRate)
    {
        var sats = rawSats.Get;
        var rate = new ExchangeRate((1 + (rawRate.Get % 10_000_000)).ToString(System.Globalization.CultureInfo.InvariantCulture), Currency.Usd, "test", _rate.AsOf);
        PriceQuote quote;
        try
        {
            quote = PricingRules.Quote(TitlePrice.Fixed(PriceAmount.InSats(sats)), null, rate);
        }
        catch (PriceRejectedException)
        {
            // Under $1 at this rate: the exact value is below 100 cents.
            return MoneyConverter.ToMoney(new Sats(sats).ToMilliSats(), rate, RoundingRule.Down).MinorUnits < 100;
        }

        var exactUp = MoneyConverter.ToMoney(new Sats(sats).ToMilliSats(), rate, RoundingRule.Up).MinorUnits;
        return quote.Amount == new Sats(sats).ToMilliSats() && quote.Usd.MinorUnits <= exactUp && quote.Usd.MinorUnits >= 100;
    }
}
