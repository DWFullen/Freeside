using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Payments.Btcpay;
using NBitcoin;
using NBitcoin.DataEncoders;
using NBitcoin.WalletPolicies;

namespace Freeside.Infrastructure.Payouts;

/// <summary>The output types a payout key may use: native SegWit (BIP84) or Taproot (BIP86), AGENTS.md §4.9.</summary>
public enum OnchainScriptType
{
    /// <summary><c>wpkh(…)</c>: <c>bc1q…</c> addresses.</summary>
    P2wpkh = 1,

    /// <summary><c>tr(…)</c>, key path only: <c>bc1p…</c> addresses.</summary>
    P2tr = 2,
}

/// <summary>Why a payout key was refused. The message shown for each never repeats what was pasted.</summary>
public enum PayoutKeyProblem
{
    Empty = 1,

    /// <summary>An xprv, tprv, zprv, WIF or similar (AGENTS.md §2, invariant 1).</summary>
    PrivateKey = 2,

    /// <summary>Looks like a list of seed words.</summary>
    SeedPhrase = 3,

    /// <summary>A single address, or <c>addr(…)</c> (project.md P6).</summary>
    SingleAddress = 4,

    /// <summary>A mainnet key on a test network, or the reverse (AGENTS.md §2, invariant 4).</summary>
    WrongNetwork = 5,

    /// <summary>Valid, but not a type the platform accepts (nested SegWit, legacy, multisig, scripts).</summary>
    Unsupported = 6,

    /// <summary>A descriptor that derives one fixed key instead of a fresh address per order (P6).</summary>
    NotRanged = 7,

    BadChecksum = 8,

    Malformed = 9,
}

/// <summary>A payout key that can't be used. <see cref="Exception.Message"/> is safe to show and to log.</summary>
public sealed class PayoutKeyRejectedException : Exception
{
    public PayoutKeyRejectedException()
    {
    }

    public PayoutKeyRejectedException(string message)
        : base(message)
    {
    }

    public PayoutKeyRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PayoutKeyRejectedException(PayoutKeyProblem problem)
        : base(Describe(problem))
    {
        Problem = problem;
    }

    public PayoutKeyProblem Problem { get; } = PayoutKeyProblem.Malformed;

    public static string Describe(PayoutKeyProblem problem) => problem switch
    {
        PayoutKeyProblem.Empty => "Paste your wallet's account xpub, zpub or output descriptor.",
        PayoutKeyProblem.PrivateKey =>
            "That is a private key. Never paste a private key into any website. Freeside only needs your wallet's public key (xpub). " +
            "If you pasted it anywhere else, move your funds to a new wallet.",
        PayoutKeyProblem.SeedPhrase =>
            "That looks like a seed phrase. Never type your seed words into any website. Freeside only needs your wallet's public key (xpub). " +
            "If you entered them anywhere else, move your funds to a new wallet.",
        PayoutKeyProblem.SingleAddress =>
            "A single address can't be used: every order needs a fresh address. Export your wallet's account xpub or descriptor instead.",
        PayoutKeyProblem.WrongNetwork => "That key is for a different Bitcoin network than this site uses.",
        PayoutKeyProblem.Unsupported =>
            "Only native SegWit (wpkh, zpub, bc1q…) and Taproot (tr, bc1p…) single-key wallets are supported.",
        PayoutKeyProblem.NotRanged =>
            "That descriptor derives a single address. Use one ending in /0/* or /<0;1>/*, so every order gets a fresh address.",
        PayoutKeyProblem.BadChecksum => "The descriptor's checksum (after #) doesn't match. Copy it again from your wallet.",
        _ => "That isn't an xpub, zpub or output descriptor this site can read.",
    };
}

/// <summary>
/// A developer's watch-only on-chain payout key (project.md §4.2, P6, P9), parsed and checked for
/// this environment's network. Accepts a bare account xpub/tpub, a SLIP-132 zpub/vpub, or a
/// BIP-380 descriptor <c>wpkh(KEY/0/*)</c> or <c>tr(KEY/0/*)</c> (also <c>/&lt;0;1&gt;/*</c>), with
/// an optional key origin and checksum. Receive addresses are <c>KEY/0/i</c>, the chain BTCPay
/// uses. The key is confidential (AGENTS.md §2, invariant 8): <see cref="ToString"/> redacts it.
/// </summary>
public sealed partial class OnchainPayoutKey
{
    /// <summary>Most addresses a preview shows.</summary>
    public const int MaxPreview = 50;

    private const int _maxInputLength = 1_000;

    // BIP-32 and SLIP-132 version bytes of extended public keys.
    private const uint _xpub = 0x0488B21E;
    private const uint _tpub = 0x043587CF;
    private const uint _zpub = 0x04B24746;
    private const uint _vpub = 0x045F1CF6;
    private const uint _ypub = 0x049D7CB2;
    private const uint _upub = 0x044A5262;
    private const uint _zpubMultisig = 0x02AA7ED3;
    private const uint _vpubMultisig = 0x02575483;
    private const uint _ypubMultisig = 0x0295B43F;
    private const uint _upubMultisig = 0x024289EF;

    private readonly ExtPubKey _account;
    private readonly Network _network;

    private OnchainPayoutKey(OnchainScriptType scriptType, ExtPubKey account, RootedKeyPath? origin, BitcoinNetwork network)
    {
        ScriptType = scriptType;
        _account = account;
        _network = BtcpayNetworks.ToNBitcoin(network);
        Origin = origin;
        Network = network;
        var key = account.ToString(_network);
        var body = $"{(scriptType == OnchainScriptType.P2wpkh ? "wpkh" : "tr")}({(origin is null ? "" : $"[{FormatOrigin(origin)}]")}{key}/0/*)";
        Descriptor = $"{body}#{Miniscript.GetCheckSum(body)}";
        BtcpayDerivationScheme = scriptType == OnchainScriptType.P2wpkh ? key : key + "-[taproot]";
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Descriptor)));
    }

    public OnchainScriptType ScriptType { get; }

    public BitcoinNetwork Network { get; }

    /// <summary>The master fingerprint and path of the account key, when the wallet gave them.</summary>
    public RootedKeyPath? Origin { get; }

    /// <summary>
    /// The normalized BIP-380 descriptor, with checksum: what the developer signs (payments.md §3.1).
    /// Confidential.
    /// </summary>
    public string Descriptor { get; }

    /// <summary>The same key in NBXplorer's format, which BTCPay stores. Confidential.</summary>
    public string BtcpayDerivationScheme { get; }

    /// <summary>BTCPay's <c>accountKeyPath</c> (<c>fingerprint/84'/0'/0'</c>), when the origin is known.</summary>
    public string? BtcpayAccountKeyPath => Origin is null ? null : $"{Origin.MasterFingerprint}/{Origin.KeyPath}";

    /// <summary>SHA-256 of <see cref="Descriptor"/>, lowercase hex: tells keys apart without revealing them.</summary>
    public string Sha256 { get; }

    /// <summary>
    /// Parses <paramref name="input"/> for <paramref name="network"/>. Throws
    /// <see cref="PayoutKeyRejectedException"/>, whose message never contains the input.
    /// </summary>
    public static OnchainPayoutKey Parse(string? input, BitcoinNetwork network)
    {
        var text = input?.Trim() ?? "";
        if (text.Length == 0)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.Empty);
        }

        if (text.Length > _maxInputLength)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed);
        }

        // Before anything else, so a private key or seed is never parsed further or echoed.
        if (ContainsPrivateKey(text))
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.PrivateKey);
        }

        if (SeedWords().IsMatch(text))
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.SeedPhrase);
        }

        if (IsAddress(text) || text.StartsWith("addr(", StringComparison.OrdinalIgnoreCase))
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.SingleAddress);
        }

        var testNetwork = network != BitcoinNetwork.Mainnet;
        if (Base58Token().IsMatch(text))
        {
            var (key, version) = DecodeExtPubKey(text);
            var (isTest, supported) = Classify(version, allowSlip132: true);
            return supported
                ? new OnchainPayoutKey(OnchainScriptType.P2wpkh, RequireNetwork(key, isTest, testNetwork), null, network)
                : throw new PayoutKeyRejectedException(PayoutKeyProblem.Unsupported);
        }

        return ParseDescriptor(text, network, testNetwork);
    }

    /// <summary>
    /// The receive addresses <c>0/start</c> to <c>0/(start + count − 1)</c>, so the developer can
    /// compare them with their own wallet (project.md §4.2).
    /// </summary>
    public IReadOnlyList<string> ReceiveAddresses(int start, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxPreview);
        var external = _account.Derive(0);
        var type = ScriptType == OnchainScriptType.P2wpkh ? ScriptPubKeyType.Segwit : ScriptPubKeyType.TaprootBIP86;
        return [.. Enumerable.Range(start, count).Select(i => external.Derive((uint)i).PubKey.GetAddress(type, _network).ToString())];
    }

    /// <summary>True if <paramref name="address"/> is <c>0/i</c> for some i in [0, <paramref name="window"/>).</summary>
    public bool Owns(string address, int window)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(window, 1);
        for (var start = 0; start < window; start += MaxPreview)
        {
            if (ReceiveAddresses(start, Math.Min(MaxPreview, window - start)).Contains(address, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public override string ToString() => $"OnchainPayoutKey({ScriptType}, {Network}, [redacted])";

    private static OnchainPayoutKey ParseDescriptor(string text, BitcoinNetwork network, bool testNetwork)
    {
        var body = text;
        var hash = text.LastIndexOf('#');
        if (hash >= 0)
        {
            body = text[..hash];
            var checksum = text[(hash + 1)..];
            string expected;
            try
            {
                expected = Miniscript.GetCheckSum(body);
            }
            catch (FormatException)
            {
                throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed);
            }

            if (!string.Equals(checksum, expected, StringComparison.Ordinal))
            {
                throw new PayoutKeyRejectedException(PayoutKeyProblem.BadChecksum);
            }
        }

        var match = DescriptorSyntax().Match(body);
        if (!match.Success)
        {
            throw new PayoutKeyRejectedException(TopLevel().IsMatch(body) ? PayoutKeyProblem.Unsupported : PayoutKeyProblem.Malformed);
        }

        var scriptType = match.Groups["fn"].Value == "wpkh" ? OnchainScriptType.P2wpkh : OnchainScriptType.P2tr;
        var (key, version) = DecodeExtPubKey(match.Groups["key"].Value);

        // BIP-380 keys are xpub or tpub; the script type comes from the function, not the prefix.
        var (isTest, supported) = Classify(version, allowSlip132: false);
        if (!supported)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.Unsupported);
        }

        var path = match.Groups["path"].Value;
        if (path is not ("/0/*" or "/<0;1>/*"))
        {
            throw new PayoutKeyRejectedException(path.Contains('*', StringComparison.Ordinal) ? PayoutKeyProblem.Unsupported : PayoutKeyProblem.NotRanged);
        }

        RootedKeyPath? origin = null;
        if (match.Groups["fp"].Success)
        {
            var originPath = match.Groups["origin"].Value.Replace('h', '\'').Replace('H', '\'');
            origin = new RootedKeyPath(
                new HDFingerprint(Convert.FromHexString(match.Groups["fp"].Value)),
                originPath.Length == 0 ? KeyPath.Empty : KeyPath.Parse(originPath.TrimStart('/')));
            if (origin.KeyPath.Length != key.Depth)
            {
                // The origin describes a different key than the one given.
                throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed);
            }
        }

        return new OnchainPayoutKey(scriptType, RequireNetwork(key, isTest, testNetwork), origin, network);
    }

    private static ExtPubKey RequireNetwork(ExtPubKey key, bool keyIsTest, bool networkIsTest) =>
        keyIsTest == networkIsTest ? key : throw new PayoutKeyRejectedException(PayoutKeyProblem.WrongNetwork);

    private static (bool IsTest, bool Supported) Classify(uint version, bool allowSlip132) => version switch
    {
        _xpub => (false, true),
        _tpub => (true, true),
        _zpub => (false, allowSlip132),
        _vpub => (true, allowSlip132),
        _ypub or _ypubMultisig or _zpubMultisig => (false, false),
        _upub or _upubMultisig or _vpubMultisig => (true, false),
        _ => throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed),
    };

    private static (ExtPubKey Key, uint Version) DecodeExtPubKey(string token)
    {
        byte[] data;
        try
        {
            data = Encoders.Base58Check.DecodeData(token);
        }
        catch (FormatException)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed);
        }

        if (data.Length != 78)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed);
        }

        var version = (uint)(data[0] << 24 | data[1] << 16 | data[2] << 8 | data[3]);
        try
        {
            return (new ExtPubKey(data.AsSpan(4)), version);
        }
        catch (FormatException)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed);
        }
        catch (ArgumentException)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.Malformed);
        }
    }

    /// <summary>
    /// Any Base58Check token that decodes to an extended private key (any SLIP-132 prefix: byte 45
    /// is 0x00 before the 32-byte key) or a WIF private key.
    /// </summary>
    private static bool ContainsPrivateKey(string text)
    {
        foreach (Match token in Base58Run().Matches(text))
        {
            byte[] data;
            try
            {
                data = Encoders.Base58Check.DecodeData(token.Value);
            }
            catch (FormatException)
            {
                continue;
            }

            if ((data.Length == 78 && data[45] == 0x00)
                || (data.Length is 33 or 34 && data[0] is 0x80 or 0xEF))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAddress(string text)
    {
        foreach (var candidate in new[] { NBitcoin.Network.Main, NBitcoin.Network.TestNet, NBitcoin.Network.RegTest })
        {
            try
            {
                BitcoinAddress.Create(text, candidate);
                return true;
            }
            catch (FormatException)
            {
            }
        }

        return false;
    }

    private static string FormatOrigin(RootedKeyPath origin) =>
        origin.KeyPath.Length == 0
            ? origin.MasterFingerprint.ToString()
            : $"{origin.MasterFingerprint}/{string.Join('/', origin.KeyPath.Indexes.Select(i => i >= 0x80000000 ? (i - 0x80000000).ToString(CultureInfo.InvariantCulture) + "h" : i.ToString(CultureInfo.InvariantCulture)))}";

    [GeneratedRegex(@"^(?<fn>wpkh|tr)\((?:\[(?<fp>[0-9a-fA-F]{8})(?<origin>(?:/[0-9]{1,10}[hH']?)*)\])?(?<key>[1-9A-HJ-NP-Za-km-z]{100,120})(?<path>(?:/[^/()]*)*)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex DescriptorSyntax();

    [GeneratedRegex(@"^(?:pkh|sh|wsh|tr|wpkh|combo|multi|sortedmulti|raw|rawtr)\(.*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex TopLevel();

    [GeneratedRegex(@"^[1-9A-HJ-NP-Za-km-z]{100,120}$", RegexOptions.CultureInvariant)]
    private static partial Regex Base58Token();

    [GeneratedRegex(@"[1-9A-HJ-NP-Za-km-z]{50,120}", RegexOptions.CultureInvariant)]
    private static partial Regex Base58Run();

    [GeneratedRegex(@"^\s*[a-zA-Z]{3,8}(?:\s+[a-zA-Z]{3,8}){11,23}\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex SeedWords();
}
