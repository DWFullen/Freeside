using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NBitcoin;

namespace Freeside.Infrastructure.Tests.Payments.Lnurl;

/// <summary>
/// Writes signed BOLT11 invoices for the fake LNURL provider: amount, payment hash, payment
/// secret, description hash and expiry. Checked against the parser the rail uses.
/// </summary>
internal static class Bolt11
{
    private const string _charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";

    public static string Encode(Key node, string prefix, long msat, byte[] paymentHash, byte[] descriptionHash, DateTimeOffset timestamp, int expirySeconds)
    {
        var hrp = $"{prefix}{(msat * 10).ToString(CultureInfo.InvariantCulture)}p";
        var data = new List<byte>();
        data.AddRange(Groups((ulong)timestamp.ToUnixTimeSeconds(), 7));
        Field(data, 'p', ToFive(paymentHash));
        Field(data, 's', ToFive(RandomNumberGenerator.GetBytes(32)));
        Field(data, 'h', ToFive(descriptionHash));
        Field(data, 'x', Minimal((ulong)expirySeconds));

        var signed = Encoding.ASCII.GetBytes(hrp).Concat(ToEight(data)).ToArray();
        var signature = node.SignCompact(new uint256(SHA256.HashData(signed)), forceLowR: true);
        data.AddRange(ToFive([.. signature.Signature, (byte)signature.RecoveryId]));

        var checksum = Checksum(hrp, data);
        return hrp + "1" + new string([.. data.Concat(checksum).Select(b => _charset[b])]);
    }

    private static void Field(List<byte> data, char tag, IReadOnlyList<byte> value)
    {
        data.Add((byte)_charset.IndexOf(tag, StringComparison.Ordinal));
        data.AddRange(Groups((ulong)value.Count, 2));
        data.AddRange(value);
    }

    private static byte[] Groups(ulong value, int count)
    {
        var groups = new byte[count];
        for (var i = count - 1; i >= 0; i--)
        {
            groups[i] = (byte)(value & 31);
            value >>= 5;
        }

        return groups;
    }

    private static byte[] Minimal(ulong value)
    {
        var count = 1;
        while (value >> (5 * count) != 0)
        {
            count++;
        }

        return Groups(value, count);
    }

    private static List<byte> ToFive(byte[] bytes) => Convert(bytes, 8, 5, pad: true);

    private static byte[] ToEight(List<byte> groups) => [.. Convert(groups, 5, 8, pad: true)];

    private static List<byte> Convert(IEnumerable<byte> data, int from, int to, bool pad)
    {
        var acc = 0;
        var bits = 0;
        var result = new List<byte>();
        var max = (1 << to) - 1;
        foreach (var value in data)
        {
            acc = (acc << from) | value;
            bits += from;
            while (bits >= to)
            {
                bits -= to;
                result.Add((byte)((acc >> bits) & max));
            }
        }

        if (pad && bits > 0)
        {
            result.Add((byte)((acc << (to - bits)) & max));
        }

        return result;
    }

    private static byte[] Checksum(string hrp, List<byte> data)
    {
        var values = hrp.Select(c => (byte)(c >> 5)).Append((byte)0).Concat(hrp.Select(c => (byte)(c & 31))).Concat(data).Concat(new byte[6]);
        var polymod = Polymod(values) ^ 1;
        return [.. Enumerable.Range(0, 6).Select(i => (byte)((polymod >> (5 * (5 - i))) & 31))];
    }

    private static uint Polymod(IEnumerable<byte> values)
    {
        uint[] generator = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];
        uint chk = 1;
        foreach (var value in values)
        {
            var top = chk >> 25;
            chk = ((chk & 0x1ffffff) << 5) ^ value;
            for (var i = 0; i < 5; i++)
            {
                if (((top >> i) & 1) == 1)
                {
                    chk ^= generator[i];
                }
            }
        }

        return chk;
    }
}
