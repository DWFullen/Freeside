using System.Text.Json;
using Freeside.Infrastructure.Payouts.Signed;
using NBitcoin;

namespace Freeside.Infrastructure.Tests.Payouts.Signed;

/// <summary>Builds payout configs and their commitments the way a developer's signer would.</summary>
internal sealed class SignedConfigs
{
    public SignedConfigs(string developer, string host = "freesidegames.example", string network = "regtest", string nip05 = "_@studio.example")
    {
        Developer = developer;
        Host = host;
        Network = network;
        Nip05 = nip05;
        SecretKey = RandomSecret();
        PubKey = PubKeyOf(SecretKey);
        Descriptor = new ExtKey().Derive(new KeyPath("84'/1'/0'")).Neuter().ToString(NBitcoin.Network.RegTest);
    }

    public string Developer { get; }

    public string Host { get; set; }

    public string Network { get; set; }

    public string Nip05 { get; set; }

    public byte[] SecretKey { get; set; }

    public string PubKey { get; set; }

    public string Descriptor { get; set; }

    public static byte[] RandomSecret()
    {
        using var key = new Key();
        return key.ToBytes();
    }

    public static string PubKeyOf(byte[] secret)
    {
        using var key = new Key(secret);
        return Convert.ToHexStringLower(key.PubKey.TaprootInternalKey.ToBytes());
    }

    public string PayloadJson(long seq = 1, string prev = "", long notBefore = 0, string? descriptor = null, bool withStrike = true, string? pubKey = null)
    {
        var rails = new List<object> { new Dictionary<string, string> { ["rail"] = "btcpay-onchain", ["account"] = descriptor ?? Descriptor } };
        var lightning = new List<string>();
        if (withStrike)
        {
            rails.Add(new Dictionary<string, string> { ["rail"] = "strike", ["account"] = "studio" });
            lightning.Add("strike");
        }

        rails.Add(new Dictionary<string, string> { ["rail"] = "lnurl-verify", ["account"] = "studio@wallet.example" });
        lightning.Add("lnurl-verify");
        var payload = new Dictionary<string, object>
        {
            ["v"] = 1,
            ["host"] = Host,
            ["network"] = Network,
            ["developer"] = Developer,
            ["seq"] = seq,
            ["prev"] = prev,
            ["not_before"] = notBefore,
            ["nip05"] = Nip05,
            ["pubkey"] = pubKey ?? PubKey,
            ["salt"] = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            ["rails"] = rails,
            ["priority"] = new Dictionary<string, object> { ["lightning"] = lightning, ["onchain"] = new[] { "btcpay-onchain" } },
        };
        return JsonSerializer.Serialize(payload);
    }

    public NostrEvent Commit(string payloadJson, byte[]? secret = null, long createdAt = 1_766_000_000) =>
        NostrEvent.Sign(secret ?? SecretKey, createdAt, PayoutCommitment.Kind, PayoutCommitment.Tags(PayoutPayload.Parse(payloadJson)), "");

    public (string Payload, string Event, string EventId) Signed(long seq = 1, string prev = "", long notBefore = 0)
    {
        var payload = PayloadJson(seq, prev, notBefore);
        var commitment = Commit(payload);
        return (payload, commitment.ToJson(), commitment.Id);
    }
}
