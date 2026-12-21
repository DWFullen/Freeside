using System.Globalization;
using Freeside.Core.Monetary;

namespace Freeside.Core.Payments;

/// <summary>
/// The URI behind checkout's QR code and "open in wallet" link (AGENTS.md §4.7, #91): a unified
/// BIP21 URI with the on-chain address, amount and a <c>lightning=</c> BOLT11 invoice when both
/// rails apply; <c>bitcoin:</c> with the address alone; or <c>lightning:</c> alone.
/// </summary>
public static class PaymentUri
{
    public static string For(string? address, MilliSats? onChainAmount, string? bolt11)
    {
        if (address is null && bolt11 is null)
        {
            throw new ArgumentException("A payment URI needs an address or an invoice.");
        }

        if (address is null)
        {
            return "lightning:" + Require(bolt11!, nameof(bolt11));
        }

        if (onChainAmount is not { } amount)
        {
            throw new ArgumentNullException(nameof(onChainAmount));
        }

        var uri = $"bitcoin:{Require(address, nameof(address))}?amount={Btc(amount.ToSats(RoundingRule.Up))}";
        return bolt11 is null ? uri : $"{uri}&lightning={Require(bolt11, nameof(bolt11))}";
    }

    /// <summary>A BIP21 amount: decimal BTC with no trailing zeros, from whole satoshis, exactly.</summary>
    public static string Btc(Sats amount)
    {
        var whole = amount.Value / Sats.PerBitcoin;
        var fraction = amount.Value % Sats.PerBitcoin;
        return fraction == 0
            ? whole.ToString(CultureInfo.InvariantCulture)
            : $"{whole.ToString(CultureInfo.InvariantCulture)}.{fraction.ToString("D8", CultureInfo.InvariantCulture).TrimEnd('0')}";
    }

    // Addresses and BOLT11 invoices are bech32: letters and digits only, nothing to escape.
    private static string Require(string value, string name) =>
        value.Length > 0 && value.All(char.IsAsciiLetterOrDigit)
            ? value
            : throw new ArgumentException("Not a bech32 address or invoice.", name);
}
