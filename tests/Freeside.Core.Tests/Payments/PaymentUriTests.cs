using Freeside.Core.Monetary;
using Freeside.Core.Payments;

namespace Freeside.Core.Tests.Payments;

/// <summary>BIP21 URIs for checkout's QR (#91; AGENTS.md §4.7).</summary>
public sealed class PaymentUriTests
{
    private const string _address = "bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080";
    private const string _invoice = "lnbcrt250u1pjexample";

    [Fact]
    public void Both_rails_make_a_unified_BIP21_uri() =>
        Assert.Equal($"bitcoin:{_address}?amount=0.00025&lightning={_invoice}", PaymentUri.For(_address, new MilliSats(25_000_000), _invoice));

    [Fact]
    public void On_chain_alone_has_no_lightning_parameter() =>
        Assert.Equal($"bitcoin:{_address}?amount=1", PaymentUri.For(_address, new MilliSats(100_000_000_000), null));

    [Fact]
    public void Lightning_alone_uses_the_lightning_scheme() =>
        Assert.Equal($"lightning:{_invoice}", PaymentUri.For(null, null, _invoice));

    [Theory]
    [InlineData(1, "0.00000001")]
    [InlineData(10, "0.0000001")]
    [InlineData(123_456_789, "1.23456789")]
    [InlineData(2_100_000_000_000_000, "21000000")]
    [InlineData(100_000_000, "1")]
    public void Amounts_are_exact_decimal_bitcoin(long sats, string expected) =>
        Assert.Equal(expected, PaymentUri.Btc(new Sats(sats)));

    [Fact]
    public void A_partial_satoshi_rounds_up_so_the_developer_is_never_short() =>
        Assert.EndsWith("amount=0.00000002", PaymentUri.For(_address, new MilliSats(1_001), null), StringComparison.Ordinal);

    [Theory]
    [InlineData("bcrt1q?x=1")]
    [InlineData("bcrt1q&lightning=evil")]
    [InlineData("")]
    public void Anything_but_bech32_characters_is_refused(string address) =>
        Assert.Throws<ArgumentException>(() => PaymentUri.For(address, new MilliSats(1_000), null));

    [Fact]
    public void Nothing_to_pay_is_refused() =>
        Assert.Throws<ArgumentException>(() => PaymentUri.For(null, null, null));
}
