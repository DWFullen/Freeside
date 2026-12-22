using Freeside.Core.Fees;

namespace Freeside.Core.Tests.Fees;

/// <summary>The ACH banking-day calendar (#113): weekends and Federal Reserve holidays.</summary>
public sealed class BankingDaysTests
{
    // The Federal Reserve's published closures for 2026 and 2027.
    [Theory]
    [InlineData("2026-01-01")]
    [InlineData("2026-01-19")]
    [InlineData("2026-02-16")]
    [InlineData("2026-05-25")]
    [InlineData("2026-06-19")]
    [InlineData("2026-09-07")]
    [InlineData("2026-10-12")]
    [InlineData("2026-11-11")]
    [InlineData("2026-11-26")]
    [InlineData("2026-12-25")]
    [InlineData("2027-01-01")]
    [InlineData("2027-01-18")]
    [InlineData("2027-02-15")]
    [InlineData("2027-05-31")]
    [InlineData("2027-07-05")] // July 4 2027 is a Sunday: observed Monday.
    [InlineData("2027-09-06")]
    [InlineData("2027-10-11")]
    [InlineData("2027-11-11")]
    [InlineData("2027-11-25")]
    public void Fed_holidays_are_not_banking_days(string day) =>
        Assert.False(BankingDays.IsBankingDay(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("2026-07-03")] // July 4 2026 is a Saturday: the Fed doesn't move it, Friday stays open.
    [InlineData("2027-12-24")] // Christmas 2027 is a Saturday: Friday stays open.
    [InlineData("2027-12-31")] // New Year's Day 2028 is a Saturday: Friday stays open.
    [InlineData("2027-06-18")] // Juneteenth 2027 is a Saturday.
    [InlineData("2027-06-21")] // ...and isn't moved to Monday either.
    public void Days_before_a_saturday_holiday_are_banking_days(string day) =>
        Assert.True(BankingDays.IsBankingDay(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("2026-12-23", 2, "2026-12-28")] // Wed + 2 skips Christmas Friday and the weekend.
    [InlineData("2026-11-25", 2, "2026-11-30")] // Skips Thanksgiving.
    [InlineData("2026-12-18", 2, "2026-12-22")] // Fri + 2 skips the weekend.
    [InlineData("2027-07-01", 2, "2027-07-06")] // Friday Jul 2 is open; Monday Jul 5 is the observed Independence Day.
    public void Adding_banking_days_skips_weekends_and_holidays(string from, int days, string expected) =>
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            BankingDays.Add(DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture), days));
}
