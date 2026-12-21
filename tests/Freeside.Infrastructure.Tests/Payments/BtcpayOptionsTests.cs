using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>ADR 0013: https or an onion through the Tor sidecar outside regtest; no secrets in messages.</summary>
public sealed class BtcpayOptionsTests
{
    private const string _secretHost = "abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvw.onion";

    public static TheoryData<string, string?, string?, string?> Valid => new()
    {
        { "regtest", "http://127.0.0.1:49392", null, "key" },
        { "signet", $"http://{_secretHost}", "socks5://127.0.0.1:9050", "key" },
        { "mainnet", "https://btcpay.example", null, "key" },
        { "mainnet", null, null, null },
    };

    [Theory]
    [MemberData(nameof(Valid))]
    public void Accepted(string network, string? baseUrl, string? proxy, string? apiKey) =>
        Assert.True(Validate(network, new BtcpayOptions { BaseUrl = baseUrl, SocksProxy = proxy, ApiKey = apiKey }).Succeeded);

    public static TheoryData<string, string?, string?, string?, string> Invalid => new()
    {
        { "signet", "http://btcpay.example", null, "key", "must use https, or http to a .onion host" },
        { "regtest", $"http://{_secretHost}", null, "key", "needs Btcpay:SocksProxy" },
        { "regtest", "ftp://btcpay.example", null, "key", "absolute http or https URL" },
        { "regtest", "http://user:pass@btcpay.example", null, "key", "without credentials" },
        { "regtest", "not a url", null, "key", "absolute http or https URL" },
        { "regtest", "http://127.0.0.1:49392", "http://127.0.0.1:9050", "key", "socks5://host:port" },
        { "regtest", "http://127.0.0.1:49392", null, null, "Btcpay:ApiKey is required" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Refused_without_revealing_the_URL(string network, string? baseUrl, string? proxy, string? apiKey, string expected)
    {
        var result = Validate(network, new BtcpayOptions { BaseUrl = baseUrl, SocksProxy = proxy, ApiKey = apiKey });

        Assert.True(result.Failed);
        Assert.Contains(expected, result.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(_secretHost, result.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("btcpay.example", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "regtest-fixture-webhook-secret-0001", "StoreId is required")]
    [InlineData("store-1", "short", "at least 16 characters")]
    [InlineData("store-1", null, "at least 16 characters")]
    public void Each_store_needs_an_ID_and_a_real_secret(string? storeId, string? secret, string expected)
    {
        var options = new BtcpayOptions { BaseUrl = "http://127.0.0.1:49392", ApiKey = "key" };
        options.Stores.Add(new BtcpayStoreOptions { StoreId = storeId, WebhookSecret = secret });

        var result = Validate("regtest", options);

        Assert.Contains(expected, result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Stores_without_a_base_URL_are_refused() =>
        Assert.Contains("needs Btcpay:BaseUrl", Validate("regtest", new BtcpayOptions { Stores = [new BtcpayStoreOptions { StoreId = "s" }] }).FailureMessage, StringComparison.Ordinal);

    private static ValidateOptionsResult Validate(string network, BtcpayOptions options) =>
        new BtcpayOptionsValidator(Options.Create(new BitcoinOptions { Network = network })).Validate(null, options);
}
