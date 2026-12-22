namespace Freeside.Core.Fees;

/// <summary>
/// US banking days for ACH (#113): weekdays that aren't Federal Reserve holidays. The Fed closes
/// on New Year's Day, Martin Luther King Jr. Day, Washington's Birthday, Memorial Day, Juneteenth,
/// Independence Day, Labor Day, Columbus Day, Veterans Day, Thanksgiving and Christmas. A holiday
/// on a Sunday is observed the Monday after; one on a Saturday is not moved, and the Friday
/// before stays a banking day (Federal Reserve holiday schedule).
/// </summary>
public static class BankingDays
{
    public static bool IsBankingDay(DateOnly day) =>
        day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !IsHoliday(day);

    /// <summary>True when the Fed is closed for a holiday on <paramref name="day"/>.</summary>
    public static bool IsHoliday(DateOnly day)
    {
        foreach (var holiday in Holidays(day.Year))
        {
            if (Observed(holiday) == day)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The banking day <paramref name="count"/> banking days after <paramref name="day"/>.</summary>
    public static DateOnly Add(DateOnly day, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var result = day;
        while (count > 0)
        {
            result = result.AddDays(1);
            if (IsBankingDay(result))
            {
                count--;
            }
        }

        return result;
    }

    /// <summary><paramref name="day"/> if it is a banking day, otherwise the next one.</summary>
    public static DateOnly OnOrAfter(DateOnly day)
    {
        while (!IsBankingDay(day))
        {
            day = day.AddDays(1);
        }

        return day;
    }

    /// <summary>The holidays' calendar dates in <paramref name="year"/>, before Sunday observance.</summary>
    public static IEnumerable<DateOnly> Holidays(int year)
    {
        yield return new DateOnly(year, 1, 1);
        yield return Nth(year, 1, DayOfWeek.Monday, 3);
        yield return Nth(year, 2, DayOfWeek.Monday, 3);
        yield return Last(year, 5, DayOfWeek.Monday);
        yield return new DateOnly(year, 6, 19);
        yield return new DateOnly(year, 7, 4);
        yield return Nth(year, 9, DayOfWeek.Monday, 1);
        yield return Nth(year, 10, DayOfWeek.Monday, 2);
        yield return new DateOnly(year, 11, 11);
        yield return Nth(year, 11, DayOfWeek.Thursday, 4);
        yield return new DateOnly(year, 12, 25);
    }

    private static DateOnly Observed(DateOnly holiday) => holiday.DayOfWeek == DayOfWeek.Sunday ? holiday.AddDays(1) : holiday;

    private static DateOnly Nth(int year, int month, DayOfWeek weekday, int n)
    {
        var first = new DateOnly(year, month, 1);
        var offset = ((int)weekday - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(offset + ((n - 1) * 7));
    }

    private static DateOnly Last(int year, int month, DayOfWeek weekday)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        var offset = ((int)last.DayOfWeek - (int)weekday + 7) % 7;
        return last.AddDays(-offset);
    }
}
