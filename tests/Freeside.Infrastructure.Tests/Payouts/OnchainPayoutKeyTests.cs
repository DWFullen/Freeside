using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Payouts;
using NBitcoin;
using NBitcoin.WalletPolicies;
using P = Freeside.Infrastructure.Payouts.PayoutKeyProblem;

namespace Freeside.Infrastructure.Tests.Payouts;

/// <summary>
/// Payout key intake (#83): which keys are accepted, which are refused and why, and that the
/// addresses shown are the ones the wallet derives (project.md P6, P9; AGENTS.md §2 invariants 1, 4, 8, 9).
/// </summary>
public sealed class OnchainPayoutKeyTests
{
    // BIP84 and BIP86 test vectors: the mnemonic "abandon … about".
    private const string _bip84Zpub = "zpub6rFR7y4Q2AijBEqTUquhVz398htDFrtymD9xYYfG1m4wAcvPhXNfE3EfH1r1ADqtfSdVCToUG868RvUUkgDKf31mGDtKsAYz2oz2AGutZYs";
    private const string _bip84FirstAddress = "bc1qcr8te4kr609gcawutmrza0j4xv80jy8z306fyu";
    private const string _bip84SecondAddress = "bc1qnjg0jd8228aq7egyzacy8cys3knf9xvrerkf9g";
    private const string _bip86Xpub = "xpub6BgBgsespWvERF3LHQu6CnqdvfEvtMcQjYrcRzx53QJjSxarj2afYWcLteoGVky7D3UKDP9QyrLprQ3VCECoY49yfdDEHGCtMMj92pReUsQ";
    private const string _bip86FirstAddress = "bc1p5cyxnuxmeuwuvkwfem96lqzszd02n6xdcjrs20cac6yqjjwudpxqkedrcr";

    private static readonly ExtKey _master = new Mnemonic("abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about").DeriveExtKey();

    [Fact]
    public void A_zpub_is_native_segwit_and_derives_the_bip84_addresses()
    {
        var key = OnchainPayoutKey.Parse(_bip84Zpub, BitcoinNetwork.Mainnet);

        Assert.Equal(OnchainScriptType.P2wpkh, key.ScriptType);
        Assert.Equal([_bip84FirstAddress, _bip84SecondAddress], key.ReceiveAddresses(0, 2));
        Assert.StartsWith("wpkh(xpub6", key.Descriptor, StringComparison.Ordinal);
        Assert.EndsWith("/0/*)#" + Miniscript.GetCheckSum(key.Descriptor[..key.Descriptor.IndexOf('#', StringComparison.Ordinal)]), key.Descriptor, StringComparison.Ordinal);
        Assert.Null(key.BtcpayAccountKeyPath);
    }

    [Fact]
    public void A_bare_xpub_is_normalized_to_a_wpkh_descriptor_with_the_same_addresses()
    {
        var xpub = Account("84'/0'/0'").ToString(Network.Main);
        var key = OnchainPayoutKey.Parse(xpub, BitcoinNetwork.Mainnet);

        Assert.Equal($"wpkh({xpub}/0/*)#{Miniscript.GetCheckSum($"wpkh({xpub}/0/*)")}", key.Descriptor);
        Assert.Equal(xpub, key.BtcpayDerivationScheme);
        Assert.Equal(_bip84FirstAddress, key.ReceiveAddresses(0, 1)[0]);
    }

    [Fact]
    public void A_taproot_descriptor_with_origin_derives_the_bip86_addresses()
    {
        var fp = _master.GetPublicKey().GetHDFingerPrint();
        var key = OnchainPayoutKey.Parse($"tr([{fp}/86h/0h/0h]{_bip86Xpub}/0/*)", BitcoinNetwork.Mainnet);

        Assert.Equal(OnchainScriptType.P2tr, key.ScriptType);
        Assert.Equal(_bip86FirstAddress, key.ReceiveAddresses(0, 1)[0]);
        Assert.Equal(_bip86Xpub + "-[taproot]", key.BtcpayDerivationScheme);
        Assert.Equal($"{fp}/86'/0'/0'", key.BtcpayAccountKeyPath);
    }

    [Theory]
    [InlineData("wpkh({0}/0/*)")]
    [InlineData("wpkh({0}/<0;1>/*)")]
    [InlineData("wpkh([{1}/84h/1h/0h]{0}/0/*)")]
    [InlineData("wpkh([{1}/84'/1'/0']{0}/<0;1>/*)")]
    [InlineData("  wpkh({0}/0/*)  ")]
    [InlineData("{0}")]
    public void Every_accepted_spelling_of_one_key_normalizes_to_the_same_descriptor(string template)
    {
        var tpub = Account("84'/1'/0'").ToString(Network.RegTest);
        var expected = OnchainPayoutKey.Parse($"wpkh({tpub}/0/*)", BitcoinNetwork.Regtest);
        var input = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, tpub, _master.GetPublicKey().GetHDFingerPrint());

        var key = OnchainPayoutKey.Parse(input, BitcoinNetwork.Regtest);

        Assert.Equal(expected.ReceiveAddresses(0, 5), key.ReceiveAddresses(0, 5));
        if (!input.Contains('['))
        {
            Assert.Equal(expected.Sha256, key.Sha256);
        }
    }

    [Fact]
    public void A_normalized_descriptor_parses_to_itself()
    {
        var fp = _master.GetPublicKey().GetHDFingerPrint();
        var key = OnchainPayoutKey.Parse($"wpkh([{fp}/84'/1'/0']{Account("84'/1'/0'").ToString(Network.TestNet)}/<0;1>/*)", BitcoinNetwork.Signet);

        var again = OnchainPayoutKey.Parse(key.Descriptor, BitcoinNetwork.Signet);

        Assert.Equal(key.Descriptor, again.Descriptor);
        Assert.Contains("/84h/1h/0h]", key.Descriptor, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(BitcoinNetwork.Regtest, "bcrt1q")]
    [InlineData(BitcoinNetwork.Signet, "tb1q")]
    [InlineData(BitcoinNetwork.Testnet4, "tb1q")]
    public void A_vpub_is_accepted_on_every_test_network(BitcoinNetwork network, string prefix)
    {
        var key = OnchainPayoutKey.Parse(Slip132(Account("84'/1'/0'"), 0x045F1CF6), network);

        Assert.StartsWith(prefix, key.ReceiveAddresses(0, 1)[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(BitcoinNetwork.Mainnet, false)]
    [InlineData(BitcoinNetwork.Regtest, true)]
    [InlineData(BitcoinNetwork.Signet, true)]
    public void A_key_for_the_other_kind_of_network_is_refused(BitcoinNetwork network, bool mainnetKey)
    {
        var account = Account("84'/0'/0'");
        var text = mainnetKey ? account.ToString(Network.Main) : account.ToString(Network.TestNet);

        AssertRejected(P.WrongNetwork, text, network);
        AssertRejected(P.WrongNetwork, $"wpkh({text}/0/*)", network);
        AssertRejected(P.WrongNetwork, mainnetKey ? _bip84Zpub : Slip132(account, 0x045F1CF6), network);
    }

    [Theory]
    [InlineData("bc1qcr8te4kr609gcawutmrza0j4xv80jy8z306fyu", BitcoinNetwork.Mainnet)]
    [InlineData("bc1p5cyxnuxmeuwuvkwfem96lqzszd02n6xdcjrs20cac6yqjjwudpxqkedrcr", BitcoinNetwork.Mainnet)]
    [InlineData("1BvBMSEYstWetqTFn5Au4m4GFg7xJaNVN2", BitcoinNetwork.Mainnet)]
    [InlineData("3J98t1WpEZ73CNmQviecrnyiWrnqRhWNLy", BitcoinNetwork.Mainnet)]
    [InlineData("tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx", BitcoinNetwork.Signet)]
    [InlineData("bcrt1qqzqqwzg538wa738crgfsvq64j24pxqv3ufjme3", BitcoinNetwork.Regtest)]
    [InlineData("bc1qcr8te4kr609gcawutmrza0j4xv80jy8z306fyu", BitcoinNetwork.Regtest)]
    [InlineData("addr(bc1qcr8te4kr609gcawutmrza0j4xv80jy8z306fyu)", BitcoinNetwork.Mainnet)]
    public void A_single_address_is_refused(string address, BitcoinNetwork network) =>
        AssertRejected(P.SingleAddress, address, network);

    [Fact]
    public void Private_keys_are_refused_without_being_repeated()
    {
        var account = _master.Derive(new KeyPath("84'/1'/0'"));
        foreach (var secret in new[]
        {
            account.ToString(Network.RegTest),
            account.ToString(Network.Main),
            $"wpkh({account.ToString(Network.RegTest)}/0/*)",
            $"tr([{_master.GetPublicKey().GetHDFingerPrint()}/86h/1h/0h]{account.ToString(Network.RegTest)}/0/*)",
            account.PrivateKey.GetWif(Network.Main).ToString(),
            account.PrivateKey.GetWif(Network.RegTest).ToString(),
        })
        {
            var ex = AssertRejected(P.PrivateKey, secret, BitcoinNetwork.Regtest);
            Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about")]
    [InlineData("Zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo zoo vote")]
    public void Seed_words_are_refused(string words) =>
        Assert.DoesNotContain("abandon", AssertRejected(P.SeedPhrase, words, BitcoinNetwork.Mainnet).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("wpkh({0})")]
    [InlineData("wpkh({0}/0/5)")]
    [InlineData("tr({0}/0)")]
    public void A_descriptor_for_one_fixed_key_is_refused(string template) =>
        AssertRejected(P.NotRanged, string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Tpub()), BitcoinNetwork.Regtest);

    [Theory]
    [InlineData("pkh({0}/0/*)")]
    [InlineData("sh(wpkh({0}/0/*))")]
    [InlineData("wsh(sortedmulti(2,{0}/0/*,{0}/1/*))")]
    [InlineData("wpkh({0}/1/*)")]
    [InlineData("wpkh({0}/0h/*)")]
    [InlineData("wpkh({0}/0/*h)")]
    public void Script_types_and_paths_other_than_bip84_and_bip86_receive_chains_are_refused(string template) =>
        AssertRejected(P.Unsupported, string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Tpub()), BitcoinNetwork.Regtest);

    [Fact]
    public void Nested_segwit_slip132_keys_are_refused()
    {
        AssertRejected(P.Unsupported, Slip132(Account("49'/0'/0'"), 0x049D7CB2), BitcoinNetwork.Mainnet);
        AssertRejected(P.Unsupported, Slip132(Account("49'/1'/0'"), 0x044A5262), BitcoinNetwork.Regtest);
    }

    [Fact]
    public void SLIP132_prefixes_are_not_accepted_inside_a_descriptor() =>
        AssertRejected(P.Unsupported, $"wpkh({_bip84Zpub}/0/*)", BitcoinNetwork.Mainnet);

    [Fact]
    public void A_wrong_checksum_is_refused()
    {
        var body = $"wpkh({Tpub()}/0/*)";
        var good = Miniscript.GetCheckSum(body);
        Assert.Equal(OnchainScriptType.P2wpkh, OnchainPayoutKey.Parse($"{body}#{good}", BitcoinNetwork.Regtest).ScriptType);

        AssertRejected(P.BadChecksum, $"{body}#{(good[0] == 'q' ? 'p' : 'q')}{good[1..]}", BitcoinNetwork.Regtest);
    }

    [Fact]
    public void An_origin_that_does_not_match_the_key_depth_is_refused() =>
        AssertRejected(P.Malformed, $"wpkh([{_master.GetPublicKey().GetHDFingerPrint()}/84h/1h]{Tpub()}/0/*)", BitcoinNetwork.Regtest);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Nothing_is_refused_as_empty(string? input) => AssertRejected(P.Empty, input, BitcoinNetwork.Regtest);

    [Theory]
    [InlineData("hello")]
    [InlineData("wpkh(")]
    [InlineData("xpub6BgBgsespWvERF3LHQu6CnqdvfEvtMcQjYrcRzx53QJjSxarj2afYWcLteoGVky7D3UKDP9QyrLprQ3VCECoY49yfdDEHGCtMMj92pReUsR")]
    public void Garbage_is_refused_as_malformed(string input) => AssertRejected(P.Malformed, input, BitcoinNetwork.Mainnet);

    [Fact]
    public void The_key_never_appears_in_ToString()
    {
        var key = OnchainPayoutKey.Parse(_bip84Zpub, BitcoinNetwork.Mainnet);

        Assert.DoesNotContain("pub", key.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(key.Sha256, key.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Owns_finds_receive_addresses_inside_the_window_only()
    {
        var key = OnchainPayoutKey.Parse(_bip84Zpub, BitcoinNetwork.Mainnet);
        var seventieth = key.ReceiveAddresses(69, 1)[0];

        Assert.True(key.Owns(_bip84FirstAddress, 1));
        Assert.True(key.Owns(seventieth, 70));
        Assert.False(key.Owns(seventieth, 69));
        Assert.False(key.Owns("bc1p5cyxnuxmeuwuvkwfem96lqzszd02n6xdcjrs20cac6yqjjwudpxqkedrcr", 100));
    }

    private static ExtPubKey Account(string path) => _master.Derive(new KeyPath(path)).Neuter();

    private static string Tpub() => Account("84'/1'/0'").ToString(Network.RegTest);

    private static string Slip132(ExtPubKey key, uint version)
    {
        var bytes = new byte[78];
        bytes[0] = (byte)(version >> 24);
        bytes[1] = (byte)(version >> 16);
        bytes[2] = (byte)(version >> 8);
        bytes[3] = (byte)version;
        key.ToBytes().CopyTo(bytes, 4);
        return NBitcoin.DataEncoders.Encoders.Base58Check.EncodeData(bytes);
    }

    private static PayoutKeyRejectedException AssertRejected(P problem, string? input, BitcoinNetwork network)
    {
        var ex = Assert.Throws<PayoutKeyRejectedException>(() => OnchainPayoutKey.Parse(input, network));
        Assert.Equal(problem, ex.Problem);
        return ex;
    }
}
