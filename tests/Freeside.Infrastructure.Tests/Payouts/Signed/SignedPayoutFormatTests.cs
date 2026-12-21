using System.Text;
using Freeside.Infrastructure.Payouts.Signed;

namespace Freeside.Infrastructure.Tests.Payouts.Signed;

/// <summary>
/// The signed payout config's formats (#87; payments.md §3): RFC 8785 canonical JSON for the hash,
/// NIP-01 events with BIP-340 signatures, the payload's strict shape and the commitment's tags.
/// </summary>
public sealed class SignedPayoutFormatTests
{
    private static readonly string _developer = Guid.NewGuid().ToString("D");

    [Fact]
    public void Canonical_json_sorts_keys_by_utf16_code_units_as_rfc_8785_does()
    {
        // RFC 8785 §3.2.3's sorting example.
        var json = """{"\u20ac":"Euro Sign","\r":"Carriage Return","\ufb33":"Hebrew Letter Dalet With Dagesh","1":"One","\ud83d\ude00":"Emoji: Grinning Face","\u0080":"Control","\u00f6":"Latin Small Letter O With Diaeresis"}""";

        var canonical = Encoding.UTF8.GetString(CanonicalJson.Canonicalize(json));

        Assert.Equal(
            "{\"\\r\":\"Carriage Return\",\"1\":\"One\",\"\u0080\":\"Control\",\"\u00f6\":\"Latin Small Letter O With Diaeresis\",\"\u20ac\":\"Euro Sign\",\"\ud83d\ude00\":\"Emoji: Grinning Face\",\"\ufb33\":\"Hebrew Letter Dalet With Dagesh\"}",
            canonical);
    }

    [Fact]
    public void Canonical_json_escapes_strings_as_rfc_8785_does()
    {
        // RFC 8785 §3.2.2.2's string example, with whitespace between tokens removed.
        var canonical = Encoding.UTF8.GetString(CanonicalJson.Canonicalize("""{ "s" : "\u20ac$\u000F\u000aA'\u0042\u0022\u005c\\\"\/" , "a":[ 1 , 9007199254740991 ] }"""));

        Assert.Equal("{\"a\":[1,9007199254740991],\"s\":\"€$\\u000f\\nA'B\\\"\\\\\\\\\\\"/\"}", canonical);
    }

    [Theory]
    [InlineData("""{"a":1.5}""")]
    [InlineData("""{"a":1e3}""")]
    [InlineData("""{"a":9007199254740992}""")]
    [InlineData("""{"a":true}""")]
    [InlineData("""{"a":null}""")]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""{"a":"\ud800"}""")]
    public void Canonical_json_refuses_what_the_payload_never_needs(string json) =>
        Assert.Throws<FormatException>(() => CanonicalJson.Canonicalize(json));

    [Fact]
    public void Bip340_test_vector_0_verifies_and_a_changed_message_does_not()
    {
        var pubKey = Convert.FromHexString("F9308A019258C31049344F85F89D5229B531C845836F99B08601F113BCE036F9");
        var signature = Convert.FromHexString("E907831F80848D1069A5371B402410364BDF1C5F8307B0084C55F1CE2DCA821525F66A4A85EA8B71E482A74F382D2CE5EBEEE8FDB2172F477DF4900D310536C0");
        var message = new byte[32];

        Assert.True(NostrEvent.VerifyBip340(pubKey, message, signature));
        message[0] = 1;
        Assert.False(NostrEvent.VerifyBip340(pubKey, message, signature));
    }

    [Fact]
    public void A_signed_event_round_trips_through_json_and_any_change_breaks_it()
    {
        var secret = SignedConfigs.RandomSecret();
        var e = NostrEvent.Sign(secret, 1_766_000_000, 8811, [["alt", "x"], ["t", "a\"b\n"]], "");

        var parsed = NostrEvent.Parse(e.ToJson());

        Assert.True(parsed.Verify());
        Assert.Equal(e.Id, parsed.Id);
        Assert.Equal(SignedConfigs.PubKeyOf(secret), parsed.PubKey);
        Assert.False((parsed with { CreatedAt = parsed.CreatedAt + 1 }).Verify());
        Assert.False((parsed with { Tags = [["alt", "y"]] }).Verify());
        Assert.False((parsed with { PubKey = SignedConfigs.PubKeyOf(SignedConfigs.RandomSecret()) }).Verify());
    }

    [Fact]
    public void A_valid_payload_parses_and_its_hash_ignores_key_order_and_whitespace()
    {
        var configs = new SignedConfigs(_developer);
        var json = configs.PayloadJson();

        var payload = PayoutPayload.Parse(json);
        var reordered = PayoutPayload.Parse("  " + string.Join(",\n", ReverseTopLevel(json)));

        Assert.Equal(1, payload.Seq);
        Assert.Equal(["strike", "lnurl-verify"], payload.LightningPriority);
        Assert.Equal(configs.Descriptor, payload.AccountFor(Freeside.Core.Payments.RailId.BtcpayOnchain));
        Assert.Equal(payload.Sha256, reordered.Sha256);
    }

    [Theory]
    [InlineData("v", "2")]
    [InlineData("seq", "0")]
    [InlineData("seq", "1.0")]
    [InlineData("prev", "\"ab\"")]
    [InlineData("pubkey", "\"ABCDEF\"")]
    [InlineData("nip05", "\"studio.example\"")]
    [InlineData("rails", "[{\"rail\":\"strike\",\"account\":\"studio\"}]")]
    [InlineData("rails", "[{\"rail\":\"btcpay-onchain\",\"account\":\"x\"},{\"rail\":\"paypal\",\"account\":\"x\"}]")]
    [InlineData("priority", "{\"lightning\":[\"btcpay-onchain\"],\"onchain\":[\"btcpay-onchain\"]}")]
    [InlineData("priority", "{\"lightning\":[],\"onchain\":[]}")]
    [InlineData("extra", "1")]
    public void A_malformed_payload_is_refused(string field, string value)
    {
        var json = new SignedConfigs(_developer).PayloadJson();
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node[field] = System.Text.Json.Nodes.JsonNode.Parse(value);

        Assert.Throws<FormatException>(() => PayoutPayload.Parse(node.ToJsonString()));
    }

    [Fact]
    public void A_payload_with_seq_above_one_needs_a_prev_and_seq_one_must_not_have_one()
    {
        var configs = new SignedConfigs(_developer);

        Assert.Throws<FormatException>(() => PayoutPayload.Parse(configs.PayloadJson(seq: 2)));
        Assert.Throws<FormatException>(() => PayoutPayload.Parse(configs.PayloadJson(seq: 1, prev: new string('a', 64))));
        Assert.Equal(2, PayoutPayload.Parse(configs.PayloadJson(seq: 2, prev: new string('a', 64))).Seq);
    }

    [Fact]
    public void A_commitment_matches_its_payload_and_never_carries_an_account()
    {
        var configs = new SignedConfigs(_developer);
        var json = configs.PayloadJson();
        var payload = PayoutPayload.Parse(json);

        var commitment = configs.Commit(json);

        Assert.Null(PayoutCommitment.Problem(commitment, payload));
        Assert.Equal(payload.Sha256, commitment.Tag("payload"));
        Assert.DoesNotContain(configs.Descriptor, commitment.ToJson(), StringComparison.Ordinal);
        Assert.DoesNotContain("studio@wallet", commitment.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_commitment_to_another_payload_or_by_another_key_is_refused()
    {
        var configs = new SignedConfigs(_developer);
        var json = configs.PayloadJson();
        var payload = PayoutPayload.Parse(json);

        Assert.Equal("hash-mismatch", PayoutCommitment.Problem(configs.Commit(configs.PayloadJson()), payload));
        Assert.Equal("key-mismatch", PayoutCommitment.Problem(configs.Commit(json, SignedConfigs.RandomSecret()), payload));
        var signed = configs.Commit(json);
        Assert.Equal("bad-signature", PayoutCommitment.Problem(signed with { Sig = new string('0', 128) }, payload));

        var wrongTags = Freeside.Infrastructure.Payouts.Signed.NostrEvent.Sign(configs.SecretKey, 1, PayoutCommitment.Kind,
            [.. PayoutCommitment.Tags(payload).Select(t => t[0] == "seq" ? (IReadOnlyList<string>)["seq", "9"] : t)], "");
        Assert.Equal("tag-mismatch", PayoutCommitment.Problem(wrongTags, payload));
        Assert.Equal("wrong-kind", PayoutCommitment.Problem(NostrEvent.Sign(configs.SecretKey, 1, 1, PayoutCommitment.Tags(payload), ""), payload));
    }

    [Theory]
    [InlineData("_@studio.example", true)]
    [InlineData("bob.smith@studio.co.uk", true)]
    [InlineData("Bob@studio.example", false)]
    [InlineData("_@localhost", false)]
    [InlineData("_@studio.example/x", false)]
    [InlineData("studio.example", false)]
    public void Nip05_identifiers_are_lowercase_local_parts_at_dns_names(string value, bool valid) =>
        Assert.Equal(valid, Nip05Identifier.TryParse(value, out _));

    private static List<string> ReverseTopLevel(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        var properties = node.Select(p => $"\"{p.Key}\": {p.Value!.ToJsonString()}").Reverse().ToList();
        properties[0] = "{" + properties[0];
        properties[^1] += "}";
        return properties;
    }
}
