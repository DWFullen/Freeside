using Freeside.Core.Bitcoin;

namespace Freeside.Infrastructure.Payouts;

/// <summary>
/// A developer's watch-only BTCPay store for one payout key (project.md §4.2, #83). Insert-only:
/// a store's key is set once, when it is created, and a new key gets a new store, so nothing ever
/// rewrites where an existing store pays (P4). The key itself is kept only encrypted (AGENTS.md
/// §2, invariant 8).
/// </summary>
public sealed class OnchainPayoutStore
{
    public const int MaxStoreIdLength = 64;

    private OnchainPayoutStore()
    {
        BtcpayStoreId = "";
        DescriptorProtected = "";
        DescriptorSha256 = "";
        CorrelationId = "";
    }

    internal OnchainPayoutStore(Guid id, Guid developerId, string btcpayStoreId, BitcoinNetwork network, OnchainScriptType scriptType,
        string descriptorProtected, string descriptorSha256, string correlationId, DateTimeOffset now)
    {
        Id = id;
        DeveloperId = developerId;
        BtcpayStoreId = btcpayStoreId;
        Network = network;
        ScriptType = scriptType;
        DescriptorProtected = descriptorProtected;
        DescriptorSha256 = descriptorSha256;
        CorrelationId = correlationId;
        CreatedAt = now;
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    /// <summary>The <c>btcpay-onchain</c> rail account (<see cref="Core.Payments.RailChoice.Account"/>).</summary>
    public string BtcpayStoreId { get; private set; }

    public BitcoinNetwork Network { get; private set; }

    public OnchainScriptType ScriptType { get; private set; }

    /// <summary>The normalized descriptor, encrypted with Data Protection (Key Vault-wrapped keys outside regtest).</summary>
    public string DescriptorProtected { get; private set; }

    /// <summary><see cref="OnchainPayoutKey.Sha256"/>: finds a store by key without decrypting.</summary>
    public string DescriptorSha256 { get; private set; }

    public string CorrelationId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}
