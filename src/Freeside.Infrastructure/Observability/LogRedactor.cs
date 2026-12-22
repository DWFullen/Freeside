using System.Net;
using System.Text.RegularExpressions;

namespace Freeside.Infrastructure.Observability;

/// <summary>
/// Scrubs what must never reach a log (#122; AGENTS.md invariant 8, §4.10, §7.5), whatever a log
/// call passed in: extended keys and descriptors (they reveal a developer's whole payment history),
/// secrets and tokens, emails and IP addresses, and the on-chain and Lightning identifiers that
/// link a payment to a buyer (addresses, txids, invoices, preimages). Runs on the final text of
/// every log entry, so a careless message template can't leak them either.
/// <para>
/// It is a backstop, not permission: code still logs IDs (order, entitlement, invoice IDs from the
/// rail), never the values above. 64-hex strings are always redacted, because a txid, a payment
/// hash and a SHA-256 can't be told apart; log builds by their ID, not their hash.
/// </para>
/// </summary>
public static partial class LogRedactor
{
    private const RegexOptions _options = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    private static readonly (Regex Pattern, string Replacement)[] _rules =
    [
        // Output descriptors, whole: wpkh(...), tr(...), sh(wpkh(...)), with any checksum.
        (Descriptor(), "[descriptor]"),

        // BIP32 extended keys (mainnet, testnet, SLIP-132 variants): xpub, tpub, zpub, vprv, ...
        (ExtendedKey(), "[xkey]"),

        // Nostr secret keys and npubs (a buyer's npub is an identity, project.md §3.3).
        (Nostr(), "[nostr]"),

        // BOLT11 invoices and LNURLs.
        (Lightning(), "[lightning]"),

        // Secrets in key=value form: connection strings, query strings, presigned and SAS URLs.
        (SecretPair(), "${key}=[secret]"),
        (Bearer(), "${scheme} [secret]"),

        // Emails before addresses, so a local part is never read as one.
        (Email(), "[email]"),

        // Bech32 and base58 Bitcoin addresses.
        (Bech32Address(), "[address]"),

        // Txids, payment hashes, preimages, hex secrets.
        (Hex64(), "[hex64]"),

        // 256-bit tokens in base64url (claim codes, download tokens, login links).
        (Token(), "[token]"),

        // Tor onion hosts (the BTCPay node, D21).
        (Onion(), "[onion]"),

        (Ipv4(), "[ip]"),
    ];

    /// <summary>Returns <paramref name="text"/> with every sensitive value replaced by a marker.</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? "";
        }

        var result = text;
        foreach (var (pattern, replacement) in _rules)
        {
            result = pattern.Replace(result, replacement);
        }

        // Base58 only with a valid checksum, so IDs that happen to use the alphabet survive.
        result = Base58Address().Replace(result, m => IsBase58Check(m.Value) ? "[address]" : m.Value);
        return Ipv6Candidate().Replace(result, m => IsIpv6(m.Value) ? "[ip]" : m.Value);
    }

    private static bool IsBase58Check(string value)
    {
        try
        {
            return NBitcoin.DataEncoders.Encoders.Base58Check.DecodeData(value).Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // Two colons is a time of day (12:30:45); an address has three or more, or "::".
    private static bool IsIpv6(string value) =>
        (value.Contains("::", StringComparison.Ordinal) || value.Count(c => c == ':') >= 3)
        && value.Any(char.IsAsciiHexDigit)
        && IPAddress.TryParse(value, out var address)
        && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;

    [GeneratedRegex(@"\b(sh|wsh|wpkh|pkh|tr|combo|addr|raw|multi|sortedmulti|multi_a|sortedmulti_a)\((?>[^()]|\((?<d>)|\)(?<-d>))*(?(d)(?!))\)(#[a-z0-9]{8})?", _options)]
    private static partial Regex Descriptor();

    [GeneratedRegex(@"\b[xtyzuvYZUV](pub|prv)[1-9A-HJ-NP-Za-km-z]{100,112}\b", _options)]
    private static partial Regex ExtendedKey();

    [GeneratedRegex(@"\b(nsec|npub|nprofile|ncryptsec)1[02-9ac-hj-np-z]{20,}\b", _options | RegexOptions.IgnoreCase)]
    private static partial Regex Nostr();

    [GeneratedRegex(@"\b(lightning:)?(ln(bc|tb|tbs|bcrt|sb)[0-9]*[munp]?1[02-9ac-hj-np-z]{20,}|lnurl1[02-9ac-hj-np-z]{20,})\b", _options | RegexOptions.IgnoreCase)]
    private static partial Regex Lightning();

    [GeneratedRegex(@"(?<key>\b(password|pwd|secret|client_secret|api[_-]?key|apikey|token|access[_-]?token|refresh[_-]?token|sig|signature|x-amz-signature|x-amz-credential|x-amz-security-token|sharedaccesskey|accountkey|k1))\s*[=:]\s*(""[^""]*""|'[^']*'|[^\s;&,""']+)", _options | RegexOptions.IgnoreCase)]
    private static partial Regex SecretPair();

    [GeneratedRegex(@"(?<scheme>\b(Bearer|Basic|token))\s+[A-Za-z0-9._~+/=-]{8,}", _options | RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", _options)]
    private static partial Regex Email();

    [GeneratedRegex(@"\b(bc|tb|bcrt)1[02-9ac-hj-np-z]{8,87}\b", _options | RegexOptions.IgnoreCase)]
    private static partial Regex Bech32Address();

    [GeneratedRegex(@"\b[123mn][1-9A-HJ-NP-Za-km-z]{25,34}\b", _options)]
    private static partial Regex Base58Address();

    [GeneratedRegex(@"\b[0-9a-fA-F]{64}\b", _options)]
    private static partial Regex Hex64();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])[A-Za-z0-9_-]{43}(?![A-Za-z0-9_-])", _options)]
    private static partial Regex Token();

    [GeneratedRegex(@"\b[a-z2-7]{56}\.onion\b", _options | RegexOptions.IgnoreCase)]
    private static partial Regex Onion();

    [GeneratedRegex(@"\b(25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])(\.(25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])){3}\b", _options)]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"(?<![0-9A-Za-z:])[0-9A-Fa-f:]*:[0-9A-Fa-f:]*(%[0-9A-Za-z]+)?(?![0-9A-Za-z:])", _options)]
    private static partial Regex Ipv6Candidate();
}
