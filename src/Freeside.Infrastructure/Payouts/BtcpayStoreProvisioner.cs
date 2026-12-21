using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using Freeside.Core.Bitcoin;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Freeside.Infrastructure.Payouts;

/// <summary>A store that BTCPay set up differently from what was asked. Never retried automatically.</summary>
public sealed class StoreProvisioningException : Exception
{
    public StoreProvisioningException()
    {
    }

    public StoreProvisioningException(string message)
        : base(message)
    {
    }

    public StoreProvisioningException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Creates a developer's watch-only BTCPay store for a payout key (#83, project.md §4.2): on-chain
/// only, no Lightning, no hot wallet, MediumSpeed (AGENTS.md §4.5). Runs only in the worker, with
/// its own API key (<see cref="BtcpayOptions.ProvisioningApiKey"/>), because that key can change any
/// store's xpub and the web host must never hold it (project.md P4).
/// <list type="bullet">
/// <item>A store's key is set once, right after the store is created. A new key always gets a new store.</item>
/// <item>Before the store is recorded, BTCPay's own address preview must equal the addresses Freeside derives.</item>
/// <item>Idempotent: the store's name is derived from the developer and the key, so a retry finds the store it made.</item>
/// </list>
/// </summary>
internal sealed class BtcpayStoreProvisioner(
    BtcpayClientFactory clients,
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IDataProtectionProvider dataProtection,
    IOptions<BitcoinOptions> bitcoin,
    TimeProvider time,
    ILogger<BtcpayStoreProvisioner> logger)
{
    /// <summary>Data Protection purpose for stored payout descriptors.</summary>
    public const string DescriptorPurpose = "Freeside.Payouts.OnchainDescriptor.v1";

    /// <summary>How many addresses BTCPay's preview is asked for.</summary>
    public const int VerifiedAddresses = 20;

    /// <summary>The fewest addresses BTCPay's preview must return, all agreeing with Freeside's.</summary>
    public const int MinimumVerifiedAddresses = 10;

    public const string SubjectType = "developer";

    /// <summary>Returns the BTCPay store ID for <paramref name="key"/>, creating the store if needed.</summary>
    public async Task<string> ProvisionAsync(Guid developerId, OnchainPayoutKey key, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        var network = bitcoin.Value.GetNetwork();
        if (key.Network != network)
        {
            throw new PayoutKeyRejectedException(PayoutKeyProblem.WrongNetwork);
        }

        var existing = await db.OnchainPayoutStores
            .Where(s => s.DeveloperId == developerId && s.DescriptorSha256 == key.Sha256)
            .Select(s => s.BtcpayStoreId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var client = clients.CreateProvisioning();
        var name = StoreName(developerId, key);
        var store = (await client.GetStores(cancellationToken).ConfigureAwait(false)).FirstOrDefault(s => s.Name == name);
        if (store is null)
        {
            store = await client.CreateStore(
                new CreateStoreRequest
                {
                    Name = name,
                    DefaultCurrency = "BTC",
                    SpeedPolicy = SpeedPolicy.MediumSpeed,
                    PayJoinEnabled = false,
                    LazyPaymentMethods = false,
                },
                cancellationToken).ConfigureAwait(false);
            ProvisioningLog.StoreCreated(logger, developerId, store.Id);
        }

        var methods = await client.GetStorePaymentMethods(store.Id, includeConfig: true, token: cancellationToken).ConfigureAwait(false);
        if (methods.All(m => m.PaymentMethodId != BtcpayOnchainRail.PaymentMethodId))
        {
            // Only ever on a store with no payment method yet: this one, just created (or created by
            // an earlier attempt that stopped here). An existing key is never replaced.
            var config = new JObject
            {
                ["derivationScheme"] = key.BtcpayDerivationScheme,
                ["label"] = "Freeside payout key",
            };
            if (key.BtcpayAccountKeyPath is { } accountKeyPath)
            {
                config["accountKeyPath"] = accountKeyPath;
            }

            await client.UpdateStorePaymentMethod(
                store.Id,
                BtcpayOnchainRail.PaymentMethodId,
                new UpdatePaymentMethodRequest { Enabled = true, Config = config },
                cancellationToken).ConfigureAwait(false);
            methods = await client.GetStorePaymentMethods(store.Id, includeConfig: true, token: cancellationToken).ConfigureAwait(false);
        }

        await VerifyAsync(client, store.Id, methods, key, cancellationToken).ConfigureAwait(false);

        var record = new OnchainPayoutStore(
            Guid.NewGuid(),
            developerId,
            store.Id,
            network,
            key.ScriptType,
            dataProtection.CreateProtector(DescriptorPurpose).Protect(key.Descriptor),
            key.Sha256,
            correlationId,
            time.GetUtcNow());
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                db.OnchainPayoutStores.Add(record);
                await ledger.AppendAsync(
                    new LedgerEntry
                    {
                        OccurredAt = record.CreatedAt,
                        EntryType = "payout.onchain-store-provisioned",
                        SubjectType = SubjectType,
                        SubjectId = developerId.ToString("D"),
                        NextState = store.Id,
                        Source = "provisioning",
                        Actor = "system",
                        Reason = $"{key.ScriptType} key {key.Sha256[..16]}",
                        CorrelationId = correlationId,
                        IdempotencyKey = $"payout:onchain-store:{developerId:N}:{key.Sha256}",
                    },
                    ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        ProvisioningLog.StoreRecorded(logger, developerId, store.Id, key.ScriptType);
        return store.Id;
    }

    /// <summary>Decrypts a stored payout key and parses it again for this network.</summary>
    public OnchainPayoutKey Unprotect(OnchainPayoutStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return OnchainPayoutKey.Parse(dataProtection.CreateProtector(DescriptorPurpose).Unprotect(store.DescriptorProtected), bitcoin.Value.GetNetwork());
    }

    /// <summary>The BTCPay store name (50 characters at most): identifies the developer and key without revealing the key.</summary>
    internal static string StoreName(Guid developerId, OnchainPayoutKey key) => $"fs-{developerId:N}-{key.Sha256[..12]}";

    private async Task VerifyAsync(BTCPayServerClient client, string storeId, GenericPaymentMethodData[] methods, OnchainPayoutKey key, CancellationToken cancellationToken)
    {
        var store = await client.GetStore(storeId, cancellationToken).ConfigureAwait(false);
        if (store.SpeedPolicy == SpeedPolicy.HighSpeed)
        {
            Fail(storeId, "settles at 0-conf (HighSpeed)");
        }

        var enabled = methods.Where(m => m.Enabled).Select(m => m.PaymentMethodId).ToList();
        if (enabled is not [BtcpayOnchainRail.PaymentMethodId])
        {
            Fail(storeId, $"has payment methods other than on-chain ({string.Join(", ", enabled)})");
        }

        // BTCPay 2.5.1 reports the key it stores as accountDerivation (Observed on the regtest stack).
        var config = methods.Single(m => m.PaymentMethodId == BtcpayOnchainRail.PaymentMethodId).Config;
        if (!string.Equals(config?["accountDerivation"]?.Value<string>(), key.BtcpayDerivationScheme, StringComparison.Ordinal))
        {
            Fail(storeId, "holds a different key than the one submitted");
        }

        if (config?["isHotWallet"]?.Value<bool>() != false)
        {
            Fail(storeId, "isn't watch-only (AGENTS.md §2, invariant 1)");
        }

        var preview = await client.PreviewStoreOnChainPaymentMethodAddresses(
            storeId, BtcpayOnchainRail.PaymentMethodId, 0, VerifiedAddresses, cancellationToken).ConfigureAwait(false);
        // The 2.4.4 client names the count parameter differently from the server, which then
        // returns its default of 10 (Observed). Check every address returned, and at least 10.
        var returned = preview.Addresses.ToList();
        if (returned.Count < MinimumVerifiedAddresses
            || returned.Any(a => a.Index is < 0 or >= OnchainPayoutKey.MaxPreview || a.Address != key.ReceiveAddresses(a.Index, 1)[0]))
        {
            Fail(storeId, "derives different addresses than the key does");
        }
    }

    private void Fail(string storeId, string detail)
    {
        // Left as it is for ops: a store that doesn't match what was asked can point to a tampered host (payments.md §1, attacker B).
        ProvisioningLog.VerificationFailed(logger, storeId, detail);
        throw new StoreProvisioningException($"BTCPay store {storeId} {detail}.");
    }
}

internal static partial class ProvisioningLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Created BTCPay store {StoreId} for developer {DeveloperId}.")]
    public static partial void StoreCreated(ILogger logger, Guid developerId, string storeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recorded BTCPay store {StoreId} ({ScriptType}) for developer {DeveloperId}.")]
    public static partial void StoreRecorded(ILogger logger, Guid developerId, string storeId, OnchainScriptType scriptType);

    [LoggerMessage(Level = LogLevel.Critical, Message = "BTCPay store {StoreId} failed verification: it {Detail}. Not recorded; ops must investigate (payments.md §1).")]
    public static partial void VerificationFailed(ILogger logger, string storeId, string detail);
}
