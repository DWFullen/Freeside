using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NBitcoin;
using NBitcoin.Crypto;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>
/// A NIP-01 event: its ID is SHA-256 of <c>[0,pubkey,created_at,kind,tags,content]</c> serialized
/// as NIP-01 specifies, and its signature is BIP-340 Schnorr over that ID by <see cref="PubKey"/>.
/// The cryptography is NBitcoin's libsecp256k1 port; nothing here implements a primitive (AGENTS.md §7.3).
/// </summary>
public sealed record NostrEvent(string Id, string PubKey, long CreatedAt, int Kind, IReadOnlyList<IReadOnlyList<string>> Tags, string Content, string Sig)
{
    public const int MaxJsonLength = 16 * 1024;

    /// <summary>Parses an event as clients and relays send it. Doesn't verify it.</summary>
    /// <exception cref="FormatException">Not a well-formed event.</exception>
    public static NostrEvent Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxJsonLength)
        {
            throw new FormatException("The event is too large.");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return From(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new FormatException("Not a well-formed Nostr event.", ex);
        }
    }

    public static NostrEvent From(JsonElement root)
    {
        var tags = root.GetProperty("tags").EnumerateArray()
            .Select(tag => (IReadOnlyList<string>)[.. tag.EnumerateArray().Select(v => v.GetString() ?? throw new FormatException("A tag value is null."))])
            .ToList();
        var e = new NostrEvent(
            root.GetProperty("id").GetString()!,
            root.GetProperty("pubkey").GetString()!,
            root.GetProperty("created_at").GetInt64(),
            root.GetProperty("kind").GetInt32(),
            tags,
            root.GetProperty("content").GetString()!,
            root.GetProperty("sig").GetString()!);
        if (!IsHex(e.Id, 32) || !IsHex(e.PubKey, 32) || !IsHex(e.Sig, 64) || e.CreatedAt < 0 || e.Kind is < 0 or > 65535)
        {
            throw new FormatException("The event's id, pubkey, sig, created_at or kind is malformed.");
        }

        return e;
    }

    /// <summary>The ID this event's fields hash to.</summary>
    public string ComputeId() => ComputeId(PubKey, CreatedAt, Kind, Tags, Content);

    public static string ComputeId(string pubKey, long createdAt, int kind, IReadOnlyList<IReadOnlyList<string>> tags, string content)
    {
        ArgumentNullException.ThrowIfNull(pubKey);
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(content);
        var builder = new StringBuilder("[0,");
        WriteString(builder, pubKey);
        builder.Append(',').Append(createdAt.ToString(CultureInfo.InvariantCulture))
            .Append(',').Append(kind.ToString(CultureInfo.InvariantCulture)).Append(",[");
        for (var i = 0; i < tags.Count; i++)
        {
            builder.Append(i == 0 ? "[" : ",[");
            for (var j = 0; j < tags[i].Count; j++)
            {
                if (j > 0)
                {
                    builder.Append(',');
                }

                WriteString(builder, tags[i][j]);
            }

            builder.Append(']');
        }

        builder.Append("],");
        WriteString(builder, content);
        builder.Append(']');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>True when the ID matches the fields and the signature is valid for <see cref="PubKey"/>.</summary>
    public bool Verify()
    {
        if (!IsHex(Id, 32) || !IsHex(PubKey, 32) || !IsHex(Sig, 64) || !string.Equals(ComputeId(), Id, StringComparison.Ordinal))
        {
            return false;
        }

        return VerifyBip340(Convert.FromHexString(PubKey), Convert.FromHexString(Id), Convert.FromHexString(Sig));
    }

    /// <summary>BIP-340 verification of a 64-byte signature over a 32-byte message by an x-only key.</summary>
    public static bool VerifyBip340(byte[] xOnlyPubKey, byte[] message, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(xOnlyPubKey);
        ArgumentNullException.ThrowIfNull(message);
        if (xOnlyPubKey.Length != 32 || message.Length != 32 || !SchnorrSignature.TryParse(signature, out var parsed))
        {
            return false;
        }

        try
        {
            return new TaprootPubKey(xOnlyPubKey).VerifySignature(message, parsed);
        }
        catch (FormatException)
        {
            // Not a point on the curve.
            return false;
        }
    }

    /// <summary>Signs an event with a raw secret key: for the CLI signer and tests, never on a server.</summary>
    public static NostrEvent Sign(ReadOnlySpan<byte> secretKey, long createdAt, int kind, IReadOnlyList<IReadOnlyList<string>> tags, string content)
    {
        using var key = new Key(secretKey.ToArray());
        var pubKey = Convert.ToHexStringLower(key.PubKey.TaprootInternalKey.ToBytes());
        var id = ComputeId(pubKey, createdAt, kind, tags, content);

        // A script-path signature is plain BIP-340 by the untweaked key over the given 32 bytes.
        var signature = key.SignTaprootScriptSpend(new uint256(Convert.FromHexString(id)), TaprootSigHash.Default).SchnorrSignature;
        return new NostrEvent(id, pubKey, createdAt, kind, tags, content, Convert.ToHexStringLower(signature.ToBytes()));
    }

    /// <summary>The event as JSON, in NIP-01's field names.</summary>
    public string ToJson() => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["id"] = Id,
        ["pubkey"] = PubKey,
        ["created_at"] = CreatedAt,
        ["kind"] = Kind,
        ["tags"] = Tags,
        ["content"] = Content,
        ["sig"] = Sig,
    });

    /// <summary>The first value of the first tag named <paramref name="name"/>.</summary>
    public string? Tag(string name) => Tags.FirstOrDefault(t => t.Count >= 2 && t[0] == name)?[1];

    public static bool IsHex(string? value, int bytes) =>
        value is not null && value.Length == bytes * 2 && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    // NIP-01: escape \n \" \\ \r \t \b \f; everything else as UTF-8, unescaped.
    private static void WriteString(StringBuilder builder, string value)
    {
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
                default: builder.Append(c); break;
            }
        }

        builder.Append('"');
    }
}
