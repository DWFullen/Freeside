using Freeside.Core.Bitcoin;
using NBitcoin;

namespace Freeside.Infrastructure.Payments.Btcpay;

/// <summary>Binds addresses to the configured network (AGENTS.md §2, invariant 4).</summary>
internal static class BtcpayNetworks
{
    public static Network ToNBitcoin(BitcoinNetwork network) => network switch
    {
        BitcoinNetwork.Regtest => Network.RegTest,
        BitcoinNetwork.Signet => Bitcoin.Instance.Signet,
        BitcoinNetwork.Testnet4 => Network.TestNet4,
        BitcoinNetwork.Mainnet => Network.Main,
        _ => throw new ArgumentOutOfRangeException(nameof(network), network, "Unknown network."),
    };

    /// <summary>
    /// The bech32 prefix of the network's addresses. Signet and testnet4 share <c>tb1</c>, so an
    /// address alone can't tell those two apart.
    /// </summary>
    public static string AddressPrefix(BitcoinNetwork network) => network switch
    {
        BitcoinNetwork.Regtest => "bcrt1",
        BitcoinNetwork.Signet or BitcoinNetwork.Testnet4 => "tb1",
        BitcoinNetwork.Mainnet => "bc1",
        _ => throw new ArgumentOutOfRangeException(nameof(network), network, "Unknown network."),
    };

    /// <summary>
    /// True for a native SegWit or Taproot address (AGENTS.md §4.9) that parses on <paramref name="network"/>.
    /// </summary>
    public static bool IsAddressOn(string? address, BitcoinNetwork network)
    {
        if (string.IsNullOrEmpty(address) || !address.StartsWith(AddressPrefix(network), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            BitcoinAddress.Create(address, ToNBitcoin(network));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool IsOnion(Uri url) => url.Host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase);
}
