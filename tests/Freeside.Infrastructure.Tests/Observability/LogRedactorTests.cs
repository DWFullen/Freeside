using System.Text.Json;
using Freeside.Infrastructure.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using NBitcoin;

namespace Freeside.Infrastructure.Tests.Observability;

/// <summary>Log redaction (#122; AGENTS.md invariant 8, §4.10, §7.5): every sensitive field type.</summary>
public sealed class LogRedactorTests
{
    private const string _bolt11 =
        "lnbc1pvjluezsp5zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zyg3zygspp5qqqsyqcyq5rqwzqfqqqsyqcyq5rqwzqfqqqsyqcyq5rqwzqfqypqdpl2pkx2ctnv5sxxmmwwd5kgetjypeh2ursdae8g6twvus8g6rfwvs8qun0dfjkxaq9qrsgq357wnc5r2ueh7ck6q93dj32dlqnls087fxdwk8qakdyafkq3yap9us6v52vjjsrvywa6rt52cm9r9zqt8r2t7mlcwspyetp5h2tztugp9lfyql";

    public static TheoryData<string, string> Sensitive()
    {
        var key = new ExtKey();
        var mainnet = key.Neuter().GetWif(Network.Main).ToString();
        var testnet = key.Neuter().GetWif(Network.TestNet).ToString();
        var pub = key.PrivateKey.PubKey;
        return new()
        {
            { "xpub", mainnet },
            { "tpub", testnet },
            { "xprv", key.GetWif(Network.Main).ToString() },
            { "descriptor", $"wpkh([d34db33f/84h/0h/0h]{mainnet}/0/*)#qwer1234" },
            { "nested descriptor", $"sh(wpkh({testnet}/1/*))" },
            { "bech32 mainnet", pub.GetAddress(ScriptPubKeyType.Segwit, Network.Main).ToString() },
            { "taproot", pub.GetAddress(ScriptPubKeyType.TaprootBIP86, Network.Main).ToString() },
            { "signet", pub.GetAddress(ScriptPubKeyType.Segwit, Bitcoin.Instance.Signet).ToString() },
            { "regtest", pub.GetAddress(ScriptPubKeyType.Segwit, Network.RegTest).ToString() },
            { "legacy mainnet", pub.GetAddress(ScriptPubKeyType.Legacy, Network.Main).ToString() },
            { "legacy testnet", pub.GetAddress(ScriptPubKeyType.Legacy, Network.TestNet).ToString() },
            { "p2sh", pub.GetAddress(ScriptPubKeyType.SegwitP2SH, Network.Main).ToString() },
            { "txid", new uint256(RandomUtils.GetBytes(32)).ToString() },
            { "bolt11", _bolt11 },
            { "bolt11 with scheme", "lightning:" + _bolt11.ToUpperInvariant() },
            { "lnurl", "lnurl1dp68gurn8ghj7um9wfmxjcm99e3k7mf0v9cxj0m385ekvcenxc6r2c35xvukxefcv5mkvv34x5ekzd3ev56nyd3hxqurzepexejxxepnxscrvwfnv9nxzcn9xq6xyefhvgcxxcmyxymnserxfq5fns" },
            { "npub", "npub10elfcs4fr0l0r8af98jlmgdh9c8tcxjvz9qkw038js35mp4dma8qzvjptg" },
            { "nsec", "nsec1vl029mgpspedva04g90vltkh6fvh240zqtv9k0t9af8935ke9laqsnlfe5" },
            { "email", "buyer.name+tag@example.com" },
            { "ipv4", "203.0.113.42" },
            { "ipv6", "2001:db8:85a3::8a2e:370:7334" },
            { "onion", "abcdefghijklmnopqrstuvwxyz234567abcdefghijklmnopqrstuvwx.onion" },
            { "claim code", "qT3vX9_aB-7cD2eF4gH6iJ8kL0mN1oP5rS7tU9wY2zA" },
            { "bearer", "Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJl" },
            { "connection string password", "Host=db;Username=app;Password=hunter2-correct-horse" },
            { "presigned URL", "https://r2.example/sha256/ab?X-Amz-Credential=AKIDEXAMPLE%2F20261222&X-Amz-Signature=deadbeefcafe" },
            { "SAS URL", "https://acct.blob.core.windows.net/q/x?sv=2024&sig=abcdEFGH%2Bijkl%3D" },
            { "webhook secret", "secret: regtest-fixture-webhook-secret-0001" },
            { "LNURL-auth k1", "k1=0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1" },
        };
    }

    [Theory]
    [MemberData(nameof(Sensitive))]
    public void A_sensitive_value_never_survives(string kind, string value)
    {
        var redacted = LogRedactor.Redact($"Checkout for order 42 saw {value} today.");

        Assert.DoesNotContain(SecretPart(value), redacted, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Checkout for order 42 saw ", redacted, StringComparison.Ordinal);
        Assert.True(redacted.Contains('[', StringComparison.Ordinal), kind);
    }

    [Theory]
    [InlineData("Order 7f1c2b3a4d5e6f708192a3b4c5d6e7f8 moved to Paid in 00:05:00.")]
    [InlineData("correlation checkout-1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d")]
    [InlineData("Store 8tey1pkxQoeLdaVs1o7eu6kW5xsaMuPUbArs9BfEChkv rejected: bad signature")]
    [InlineData("HTTP 503 from btcpay-onchain after 3 attempts at 12:30:45")]
    [InlineData("Entitlement 3f2504e0-4f89-11d3-9a0c-0305e82c3301, build 9b2d4c1e-1111-2222-3333-444455556666")]
    [InlineData("global::Freeside.Infrastructure.Payments.PaymentService failed")]
    public void Ordinary_operational_text_is_left_alone(string text) =>
        Assert.Equal(text, LogRedactor.Redact(text));

    [Fact]
    public void The_JSON_formatter_redacts_the_message_state_scopes_and_exception()
    {
        const string email = "buyer@example.com";
        var address = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.Main).ToString();
        var formatter = new RedactingJsonFormatter(new StaticOptions(new ConsoleFormatterOptions { IncludeScopes = true }));
        var scopes = new LoggerExternalScopeProvider();
        using var scope = scopes.Push(new Dictionary<string, object?> { [Correlation.Key] = "checkout-abc", ["Buyer"] = email });
        IReadOnlyList<KeyValuePair<string, object?>> state =
        [
            new("Address", address),
            new("Attempts", 3),
            new("{OriginalFormat}", "Paid to {Address} after {Attempts}"),
        ];
        var entry = new LogEntry<IReadOnlyList<KeyValuePair<string, object?>>>(
            LogLevel.Warning, "Test", new EventId(7, "Paid"), state, new InvalidOperationException($"Mail to {email} failed"),
            (_, _) => $"Paid to {address} after 3");
        using var output = new StringWriter();

        formatter.Write(entry, scopes, output);

        var line = output.ToString();
        Assert.DoesNotContain(address, line, StringComparison.Ordinal);
        Assert.DoesNotContain(email, line, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(line);
        var root = json.RootElement;
        Assert.Equal("Paid to [address] after 3", root.GetProperty("Message").GetString());
        Assert.Equal(3, root.GetProperty("State").GetProperty("Attempts").GetInt32());
        Assert.Equal("Paid to {Address} after {Attempts}", root.GetProperty("State").GetProperty("{OriginalFormat}").GetString());
        Assert.Equal("checkout-abc", root.GetProperty("Scopes").GetProperty(Correlation.Key).GetString());
        Assert.Equal("[email]", root.GetProperty("Scopes").GetProperty("Buyer").GetString());
        Assert.Contains("[email]", root.GetProperty("Exception").GetString(), StringComparison.Ordinal);
        Assert.Equal("Warning", root.GetProperty("Level").GetString());
    }

    // The part of each sample that must go: for key=value pairs, the value.
    private static string SecretPart(string value) => value switch
    {
        _ when value.StartsWith("Host=", StringComparison.Ordinal) => "hunter2",
        _ when value.Contains("X-Amz-Signature", StringComparison.Ordinal) => "deadbeefcafe",
        _ when value.Contains("sig=", StringComparison.Ordinal) => "abcdEFGH",
        _ when value.StartsWith("secret:", StringComparison.Ordinal) => "regtest-fixture",
        _ when value.StartsWith("k1=", StringComparison.Ordinal) => value[3..],
        _ when value.StartsWith("Bearer ", StringComparison.Ordinal) => value[7..],
        _ when value.StartsWith("lightning:", StringComparison.Ordinal) => value[10..],
        _ => value,
    };

    private sealed class StaticOptions(ConsoleFormatterOptions value) : IOptionsMonitor<ConsoleFormatterOptions>
    {
        public ConsoleFormatterOptions CurrentValue => value;

        public ConsoleFormatterOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<ConsoleFormatterOptions, string?> listener) => null;
    }
}
