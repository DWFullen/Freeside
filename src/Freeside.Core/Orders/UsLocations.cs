using System.Collections.Frozen;

namespace Freeside.Core.Orders;

/// <summary>
/// The buyer's declared US location (project.md §3.3, P5). States and DC only for now; whether
/// territories count as US sales for tax is a question for the geo-gate (#97) and counsel.
/// </summary>
public static class UsLocations
{
    private static readonly FrozenSet<string> _states = new[]
    {
        "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DE", "DC", "FL", "GA", "HI", "ID", "IL", "IN", "IA", "KS",
        "KY", "LA", "ME", "MD", "MA", "MI", "MN", "MS", "MO", "MT", "NE", "NV", "NH", "NJ", "NM", "NY", "NC",
        "ND", "OH", "OK", "OR", "PA", "RI", "SC", "SD", "TN", "TX", "UT", "VT", "VA", "WA", "WV", "WI", "WY",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsState(string? code) => code is not null && _states.Contains(code);

    /// <summary>Five digits. ZIP+4 isn't needed for state-level tax sourcing, so it isn't stored.</summary>
    public static bool IsZip(string? zip) => zip is { Length: 5 } && zip.All(char.IsAsciiDigit);

    public static string RequireState(string code) =>
        IsState(code) ? code : throw new ArgumentException($"'{code}' isn't a US state code.", nameof(code));

    public static string RequireZip(string zip) =>
        IsZip(zip) ? zip : throw new ArgumentException("A ZIP code is five digits.", nameof(zip));
}
