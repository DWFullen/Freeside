using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure;

internal static class NetworkGuard
{
    /// <summary>
    /// True when the network is valid and not regtest. A missing or invalid network is reported by
    /// the Bitcoin options validator, so it counts as "not known to be another network" here.
    /// </summary>
    public static bool IsNotRegtest(IOptions<BitcoinOptions> bitcoin)
    {
        try
        {
            return BitcoinNetworkParser.TryParse(bitcoin.Value.Network, out var network) && network != BitcoinNetwork.Regtest;
        }
        catch (OptionsValidationException)
        {
            return false;
        }
    }
}
