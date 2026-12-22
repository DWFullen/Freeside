using BTCPayServer.Lightning;
using Freeside.Core.Bitcoin;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Payments.Btcpay;
using Freeside.Infrastructure.Payments.Lnurl;
using NBitcoin;

namespace Freeside.Infrastructure.Refunds;

/// <summary>
/// Checks the destination a buyer gives for a refund (#117; AGENTS.md §4.8, invariant 11): an
/// on-chain address on this site's network, a Lightning Address, or a BOLT11 invoice on this network
/// that asks for no more than the refund and stays valid long enough for the developer to pay it.
/// </summary>
public static class RefundDestinations
{
    /// <summary>A BOLT11 invoice must stay payable this long, since the developer has days to act.</summary>
    public static readonly TimeSpan MinInvoiceLifetime = RefundRequest.Sla;

    /// <returns>The kind and the normalised destination.</returns>
    /// <exception cref="RefundRefusedException">The destination isn't usable; the message says why.</exception>
    public static (RefundDestinationKind Kind, string Destination) Parse(string? value, BitcoinNetwork network, long refundMsat, DateTimeOffset now)
    {
        var text = value?.Trim() ?? "";
        if (text.Length is 0 or > RefundRequest.MaxDestinationLength)
        {
            throw new RefundRefusedException("Enter where the refund should go: a bitcoin address, a Lightning Address or a Lightning invoice.");
        }

        if (text.StartsWith("lightning:", StringComparison.OrdinalIgnoreCase))
        {
            text = text["lightning:".Length..];
        }

        if (text.StartsWith("ln", StringComparison.OrdinalIgnoreCase) && !text.Contains('@', StringComparison.Ordinal))
        {
            return (RefundDestinationKind.LightningInvoice, Invoice(text.ToLowerInvariant(), network, refundMsat, now));
        }

        if (text.Contains('@', StringComparison.Ordinal))
        {
            return LightningAddress.TryParse(text, allowLoopback: false, out var address)
                ? (RefundDestinationKind.LightningAddress, $"{address!.Name}@{address.Host}")
                : throw new RefundRefusedException("That isn't a valid Lightning Address (name@domain).");
        }

        try
        {
            var parsed = BitcoinAddress.Create(text, BtcpayNetworks.ToNBitcoin(network));
            return (RefundDestinationKind.OnchainAddress, parsed.ToString());
        }
        catch (FormatException)
        {
            throw new RefundRefusedException($"That isn't a bitcoin address, Lightning Address or Lightning invoice for {network}.");
        }
    }

    private static string Invoice(string text, BitcoinNetwork network, long refundMsat, DateTimeOffset now)
    {
        BOLT11PaymentRequest invoice;
        try
        {
            invoice = BOLT11PaymentRequest.Parse(text, BtcpayNetworks.ToNBitcoin(network));
        }
        catch (FormatException)
        {
            throw new RefundRefusedException($"That isn't a Lightning invoice for {network}.");
        }

        if (!invoice.VerifySignature() || invoice.PaymentHash is null)
        {
            throw new RefundRefusedException("That Lightning invoice's signature doesn't check out.");
        }

        if (invoice.MinimumAmount is { } amount && amount.MilliSatoshi > refundMsat)
        {
            throw new RefundRefusedException("That Lightning invoice asks for more than the refund. Make one for the refund amount, or with no amount.");
        }

        return invoice.ExpiryDate >= now + MinInvoiceLifetime
            ? text
            : throw new RefundRefusedException($"That Lightning invoice expires too soon. The developer has up to {MinInvoiceLifetime.Days} days, so make one that lasts at least that long, or use a Lightning Address.");
    }
}

/// <summary>A refund can't be requested or changed; the message is safe to show.</summary>
public sealed class RefundRefusedException : Exception
{
    public RefundRefusedException()
    {
    }

    public RefundRefusedException(string message)
        : base(message)
    {
    }

    public RefundRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
