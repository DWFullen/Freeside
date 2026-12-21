using Freeside.Core.Monetary;

namespace Freeside.Core.Tests.Monetary;

public sealed class ExchangeRateTests
{
    private static readonly DateTimeOffset _utc = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("65000")]
    [InlineData("65000.12")]
    [InlineData("0.5")]
    [InlineData("000123.4500")]
    [InlineData("999999999999999999.999999999999999999")]
    public void Plain_positive_decimal_strings_are_accepted_and_kept_as_given(string rate) =>
        Assert.Equal(rate, new ExchangeRate(rate, Currency.Usd, "test", _utc).Rate);

    [Theory]
    [InlineData("")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1e5")]
    [InlineData("1E5")]
    [InlineData("+1")]
    [InlineData("1,000")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("1.2.3")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("１")] // fullwidth digit one
    [InlineData("1000000000000000000")] // 19 digits before the point
    [InlineData("1.0000000000000000001")] // 19 digits after it
    public void Anything_but_a_plain_decimal_is_rejected(string rate) =>
        Assert.Throws<FormatException>(() => new ExchangeRate(rate, Currency.Usd, "test", _utc));

    [Theory]
    [InlineData("-1")]
    public void A_signed_rate_is_rejected(string rate) =>
        Assert.Throws<FormatException>(() => new ExchangeRate(rate, Currency.Usd, "test", _utc));

    [Theory]
    [InlineData("0")]
    [InlineData("0.000")]
    public void A_zero_rate_is_rejected(string rate) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExchangeRate(rate, Currency.Usd, "test", _utc));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void The_source_is_required(string source) =>
        Assert.Throws<ArgumentException>(() => new ExchangeRate("65000", Currency.Usd, source, _utc));

    [Fact]
    public void The_timestamp_must_be_utc() =>
        Assert.Throws<ArgumentException>(() =>
            new ExchangeRate("65000", Currency.Usd, "test", new DateTimeOffset(2026, 9, 30, 8, 0, 0, TimeSpan.FromHours(-4))));

    [Theory]
    [InlineData("100000", "100000", 0)]
    [InlineData("100000", "102000", 200)]
    [InlineData("100000", "98000", 200)]
    [InlineData("100000.10", "102000.10", 200)]
    [InlineData("100000", "100000.01", 1)]
    public void Deviation_is_exact_basis_points_of_this_rate_rounded_up(string self, string other, long expected)
    {
        var at = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(expected, new ExchangeRate(self, Currency.Usd, "a", at).DeviationBps(new ExchangeRate(other, Currency.Usd, "b", at)));
    }

    [Fact]
    public void Rates_in_different_currencies_are_not_compared()
    {
        var at = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

        Assert.Throws<ArgumentException>(() =>
            new ExchangeRate("1", Currency.Usd, "a", at).DeviationBps(new ExchangeRate("1", Currency.FromCode("JPY"), "b", at)));
    }
}
