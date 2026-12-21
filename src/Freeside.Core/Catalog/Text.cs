namespace Freeside.Core.Catalog;

/// <summary>Checks for the free-text fields of the catalog.</summary>
internal static class Text
{
    /// <summary>Trimmed, non-empty and at most <paramref name="maxLength"/> characters.</summary>
    public static string Required(string? value, int maxLength, string name)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException($"{name} is required.", name);
        }

        return Optional(trimmed, maxLength, name)!;
    }

    /// <summary>Null or blank becomes null; otherwise trimmed and at most <paramref name="maxLength"/> characters.</summary>
    public static string? Optional(string? value, int maxLength, string name)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"{name} is longer than {maxLength} characters.", name);
        }

        foreach (var c in trimmed)
        {
            // Line breaks and tabs are fine in long text; other control characters never are.
            if (char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
            {
                throw new ArgumentException($"{name} contains a control character.", name);
            }
        }

        return trimmed;
    }

    public static DateTimeOffset Utc(DateTimeOffset value, string name) =>
        value.Offset == TimeSpan.Zero ? value : throw new ArgumentException($"{name} must be UTC.", name);
}

/// <summary>Character sets for the catalog's format checks.</summary>
internal static class CharSets
{
    public static readonly System.Buffers.SearchValues<char> LowerHex = System.Buffers.SearchValues.Create("0123456789abcdef");

    public static readonly System.Buffers.SearchValues<char> Descriptor = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789- ");

    public static readonly System.Buffers.SearchValues<char> FileNameReserved = System.Buffers.SearchValues.Create("/\\\":*?<>|;");
}
