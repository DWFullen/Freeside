using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Freeside.Core.Payments;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>One rail and the account it pays into, as signed.</summary>
public sealed record SignedRail(string Rail, string Account);

/// <summary>
/// A developer's signed payout config (payments.md §3.1): every rail, account and priority. It's
/// confidential (it holds the xpub, AGENTS.md invariant 8): stored encrypted, never logged, never
/// published. Only its hash goes to relays, salted so a guess at a handle can't be confirmed.
/// </summary>
public sealed partial record PayoutPayload
{
    public const int Version = 1;
    public const int MaxJsonLength = 8 * 1024;

    private static readonly string[] _fields = ["v", "host", "network", "developer", "seq", "prev", "not_before", "nip05", "pubkey", "salt", "rails", "priority"];

    private PayoutPayload()
    {
    }

    public required string Host { get; init; }

    public required string Network { get; init; }

    public required string Developer { get; init; }

    public required long Seq { get; init; }

    /// <summary>The event ID of the config this replaces; empty for the first.</summary>
    public required string Prev { get; init; }

    /// <summary>Unix seconds before which this config isn't active (the P4 delay, inside the signature).</summary>
    public required long NotBefore { get; init; }

    public required string Nip05 { get; init; }

    public required string PubKey { get; init; }

    public required IReadOnlyList<SignedRail> Rails { get; init; }

    public required IReadOnlyList<string> LightningPriority { get; init; }

    public required IReadOnlyList<string> OnChainPriority { get; init; }

    /// <summary><c>SHA-256(JCS(payload))</c>, lowercase hex: what the commitment event carries.</summary>
    public required string Sha256 { get; init; }

    /// <summary>The payload as submitted. Confidential.</summary>
    public required string Json { get; init; }

    public string? AccountFor(RailId rail) => Rails.FirstOrDefault(r => r.Rail == rail.Value)?.Account;

    /// <summary>
    /// Parses and checks the payload's shape (payments.md §3.1): every field present, nothing
    /// extra, known rails, the on-chain backup present (P9), priorities drawn from the rails.
    /// Environment checks (host, network, developer) are the verifier's.
    /// </summary>
    /// <exception cref="FormatException">With a message safe to show the developer; it never echoes accounts.</exception>
    public static PayoutPayload Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxJsonLength)
        {
            throw new FormatException("The payout config is too large.");
        }

        var canonical = CanonicalJson.Canonicalize(json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("The payout config must be a JSON object.");
        }

        var names = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (!names.SetEquals(_fields))
        {
            throw new FormatException("The payout config must have exactly these fields: " + string.Join(", ", _fields) + ".");
        }

        if (Int(root, "v") != Version)
        {
            throw new FormatException($"Unknown payout config version; this platform reads version {Version}.");
        }

        var seq = Int(root, "seq");
        var notBefore = Int(root, "not_before");
        var prev = Text(root, "prev");
        var pubKey = Text(root, "pubkey");
        var salt = Text(root, "salt");
        var nip05 = Text(root, "nip05");
        if (seq < 1 || notBefore < 0)
        {
            throw new FormatException("seq starts at 1, and not_before is Unix seconds.");
        }

        if (!(prev.Length == 0 || NostrEvent.IsHex(prev, 32)) || !NostrEvent.IsHex(pubKey, 32) || !NostrEvent.IsHex(salt, 32))
        {
            throw new FormatException("prev, pubkey and salt must be 32 bytes of lowercase hex (prev may be empty).");
        }

        if ((seq == 1) != (prev.Length == 0))
        {
            throw new FormatException("Only the first config (seq 1) has an empty prev.");
        }

        if (!Nip05Identifier.TryParse(nip05, out _))
        {
            throw new FormatException("nip05 must be an identifier such as _@studio.example.");
        }

        var rails = new List<SignedRail>();
        foreach (var rail in Array(root, "rails"))
        {
            if (rail.ValueKind != JsonValueKind.Object || rail.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["account", "rail"]) is false)
            {
                throw new FormatException("Each rail is an object with exactly rail and account.");
            }

            var id = Text(rail, "rail");
            var account = Text(rail, "account");
            if (id != RailId.Strike.Value && id != RailId.BtcpayOnchain.Value && id != RailId.LnurlVerify.Value)
            {
                throw new FormatException($"Unknown rail '{Safe(id)}'.");
            }

            if (account.Length is 0 or > 1_000)
            {
                throw new FormatException($"The {id} account is empty or too long.");
            }

            rails.Add(new SignedRail(id, account));
        }

        if (rails.Select(r => r.Rail).Distinct(StringComparer.Ordinal).Count() != rails.Count)
        {
            throw new FormatException("Each rail appears once.");
        }

        // P9: a storefront never runs without a self-custodial on-chain destination.
        if (rails.All(r => r.Rail != RailId.BtcpayOnchain.Value))
        {
            throw new FormatException("The btcpay-onchain rail (your watch-only key) is required.");
        }

        var priority = root.GetProperty("priority");
        if (priority.ValueKind != JsonValueKind.Object || priority.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["lightning", "onchain"]) is false)
        {
            throw new FormatException("priority is an object with exactly lightning and onchain.");
        }

        var lightning = Array(priority, "lightning").Select(e => Str(e)).ToList();
        var onChain = Array(priority, "onchain").Select(e => Str(e)).ToList();
        foreach (var list in new[] { lightning, onChain })
        {
            if (list.Distinct(StringComparer.Ordinal).Count() != list.Count || list.Any(id => rails.All(r => r.Rail != id)))
            {
                throw new FormatException("Each priority list names rails from rails, once each.");
            }
        }

        if (onChain.All(id => id != RailId.BtcpayOnchain.Value))
        {
            throw new FormatException("The on-chain priority must include btcpay-onchain.");
        }

        if (lightning.Contains(RailId.BtcpayOnchain.Value) || onChain.Contains(RailId.LnurlVerify.Value))
        {
            throw new FormatException("btcpay-onchain is on-chain only, and lnurl-verify is Lightning only.");
        }

        return new PayoutPayload
        {
            Host = Text(root, "host"),
            Network = Text(root, "network"),
            Developer = Text(root, "developer"),
            Seq = seq,
            Prev = prev,
            NotBefore = notBefore,
            Nip05 = nip05,
            PubKey = pubKey,
            Rails = rails,
            LightningPriority = lightning,
            OnChainPriority = onChain,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(canonical)),
            Json = json,
        };
    }

    private static long Int(JsonElement root, string name) =>
        root.GetProperty(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var result)
            ? result
            : throw new FormatException($"{name} must be an integer.");

    private static string Text(JsonElement root, string name) => Str(root.GetProperty(name), name);

    private static string Str(JsonElement value, string name = "value") =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new FormatException($"{name} must be a string.");

    private static JsonElement.ArrayEnumerator Array(JsonElement root, string name) =>
        root.GetProperty(name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : throw new FormatException($"{name} must be an array.");

    private static string Safe(string value) => RailText().IsMatch(value) ? value : "?";

    [GeneratedRegex("^[a-z0-9-]{1,32}$")]
    private static partial Regex RailText();
}

/// <summary>A NIP-05 identifier, <c>local@domain</c>, lowercased.</summary>
public sealed partial record Nip05Identifier(string LocalPart, string Domain)
{
    public static bool TryParse(string? value, out Nip05Identifier? identifier)
    {
        identifier = null;
        if (value is null || value.Length > 254 || !Format().IsMatch(value))
        {
            return false;
        }

        var at = value.IndexOf('@', StringComparison.Ordinal);
        identifier = new Nip05Identifier(value[..at], value[(at + 1)..]);
        return true;
    }

    public override string ToString() => $"{LocalPart}@{Domain}";

    // NIP-05: local-part is a-z0-9-_. (case-insensitive, we require lowercase); domain is a DNS name.
    [GeneratedRegex("^[a-z0-9._-]{1,64}@(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Format();
}
