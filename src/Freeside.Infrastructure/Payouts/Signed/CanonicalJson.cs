using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>
/// RFC 8785 (JCS) for the payout payload's restricted schema (payments.md §3.1): objects, arrays,
/// strings, and integers of magnitude below 2^53. Keys sort by UTF-16 code units; strings escape
/// only <c>"</c>, <c>\</c> and control characters; no whitespace. Anything outside the schema
/// (floats, booleans, null, duplicate keys) is refused rather than guessed at.
/// </summary>
public static class CanonicalJson
{
    private const long _maxSafeInteger = (1L << 53) - 1;

    /// <summary>Parses <paramref name="json"/> and returns its canonical UTF-8 bytes.</summary>
    /// <exception cref="FormatException">Not JSON, or outside the schema.</exception>
    public static byte[] Canonicalize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            return Encoding.UTF8.GetBytes(Serialize(document.RootElement));
        }
        catch (JsonException ex)
        {
            throw new FormatException("Not valid JSON.", ex);
        }
        catch (InvalidOperationException ex)
        {
            // A lone surrogate in a string: RFC 8785 needs well-formed Unicode.
            throw new FormatException("Strings must be well-formed Unicode.", ex);
        }
    }

    public static string Serialize(JsonElement element)
    {
        var builder = new StringBuilder();
        Write(builder, element);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = element.EnumerateObject().ToList();
                if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Count)
                {
                    throw new FormatException("Duplicate keys aren't allowed.");
                }

                builder.Append('{');
                var first = true;
                foreach (var property in properties.OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    WriteString(builder, property.Name);
                    builder.Append(':');
                    Write(builder, property.Value);
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem)
                    {
                        builder.Append(',');
                    }

                    firstItem = false;
                    Write(builder, item);
                }

                builder.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(builder, element.GetString()!);
                break;
            case JsonValueKind.Number:
                if (!element.TryGetInt64(out var value) || value > _maxSafeInteger || value < -_maxSafeInteger
                    || element.GetRawText().AsSpan().IndexOfAny(".eE") >= 0)
                {
                    throw new FormatException($"Only integers below 2^53 are allowed, not {element.GetRawText()}.");
                }

                builder.Append(value.ToString(CultureInfo.InvariantCulture));
                break;
            default:
                throw new FormatException($"{element.ValueKind} values aren't allowed.");
        }
    }

    /// <summary>ECMAScript JSON.stringify string escaping, as RFC 8785 §3.2.2.2 requires.</summary>
    internal static void WriteString(StringBuilder builder, string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(value[i]))
            {
                throw new FormatException("Strings must be valid Unicode: a lone surrogate isn't allowed.");
            }
        }

        builder.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case < ' ': builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: builder.Append(c); break;
            }
        }

        builder.Append('"');
    }
}
