using System.Security.Cryptography;
using System.Text;
using Freeside.Infrastructure.Payments.Btcpay;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>AGENTS.md §2, invariant 6 and §4.6, against webhooks captured from BTCPay 2.5.1.</summary>
public sealed class BtcpayWebhookTests
{
    public static TheoryData<string> Fixtures => [.. BtcpayFixtures.Names];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Every_captured_webhook_verifies_with_its_secret(string name) =>
        Assert.True(BtcpayWebhook.IsValidSignature(BtcpayFixtures.Body(name), BtcpayFixtures.Signature(name), BtcpayFixtures.Secret));

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Changing_any_byte_breaks_the_signature(string name)
    {
        var body = BtcpayFixtures.Body(name);
        for (var i = 0; i < body.Length; i += 37)
        {
            var tampered = body.ToArray();
            tampered[i] ^= 0x01;
            Assert.False(BtcpayWebhook.IsValidSignature(tampered, BtcpayFixtures.Signature(name), BtcpayFixtures.Secret));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256=")]
    [InlineData("sha256=zz")]
    [InlineData("sha256=abcd")]
    [InlineData("sha1=0123456789abcdef0123456789abcdef01234567")]
    public void Malformed_signature_headers_are_rejected(string? header) =>
        Assert.False(BtcpayWebhook.IsValidSignature(BtcpayFixtures.Body("paid-07-InvoiceSettled"), header, BtcpayFixtures.Secret));

    [Fact]
    public void The_wrong_secret_is_rejected() =>
        Assert.False(BtcpayWebhook.IsValidSignature(
            BtcpayFixtures.Body("paid-07-InvoiceSettled"), BtcpayFixtures.Signature("paid-07-InvoiceSettled"), BtcpayFixtures.Secret + "x"));

    /// <summary>BTCPay signs with an empty key when a webhook has no secret; we must not accept that.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Without_a_secret_even_a_correctly_computed_signature_is_rejected(string? secret)
    {
        var body = BtcpayFixtures.Body("paid-07-InvoiceSettled");
        var emptyKeySignature = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(ReadOnlySpan<byte>.Empty, body));

        Assert.False(BtcpayWebhook.IsValidSignature(body, emptyKeySignature, secret));
    }

    [Fact]
    public void Uppercase_hex_is_accepted() =>
        Assert.True(BtcpayWebhook.IsValidSignature(
            BtcpayFixtures.Body("paid-07-InvoiceSettled"), "sha256=" + BtcpayFixtures.Signature("paid-07-InvoiceSettled")[7..].ToUpperInvariant(), BtcpayFixtures.Secret));

    [Fact]
    public void A_redelivery_has_the_same_dedupe_key_as_the_original()
    {
        var original = BtcpayWebhook.Parse(BtcpayFixtures.Body("paid-07-InvoiceSettled"))!;
        var redelivery = BtcpayWebhook.Parse(BtcpayFixtures.Body("paid-08-InvoiceSettled-redelivery"))!;

        Assert.NotEqual(original.DeliveryId, redelivery.DeliveryId);
        Assert.Equal(original.DedupeKey, redelivery.DedupeKey);
        Assert.Equal(("InvoiceSettled", BtcpayFixtures.StoreId, "fixture-correlation"), (original.Type, original.StoreId, original.CorrelationId));
        Assert.True(original.IsInvoiceEvent);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"type":"InvoiceSettled"}""")]
    [InlineData("""{"deliveryId":"d1"}""")]
    [InlineData("""{"deliveryId":7,"type":"InvoiceSettled"}""")]
    public void Bodies_that_are_not_webhook_events_parse_to_null(string body) =>
        Assert.Null(BtcpayWebhook.Parse(Encoding.UTF8.GetBytes(body)));
}
