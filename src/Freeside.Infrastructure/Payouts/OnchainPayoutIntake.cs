using System.Text.Json;
using Freeside.Core.Bitcoin;
using Freeside.Core.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payouts;

/// <summary>What the developer sees before submitting a key: its type and its first receive addresses.</summary>
public sealed record OnchainPayoutPreview(OnchainScriptType ScriptType, string KeyId, IReadOnlyList<string> Addresses);

/// <summary>A developer's provisioned on-chain payout store, without the key.</summary>
public sealed record OnchainPayoutStoreSummary(string BtcpayStoreId, OnchainScriptType ScriptType, string KeyId, DateTimeOffset CreatedAt);

/// <summary>
/// The web side of on-chain payout key intake (#83): parse and check a pasted key, show its first
/// addresses, and queue the worker to create its BTCPay store. The web host never talks to BTCPay
/// with the provisioning key; the job carries the key encrypted (AGENTS.md §2, invariant 8).
/// </summary>
public sealed class OnchainPayoutIntake(
    FreesideDbContext db,
    IJobScheduler jobs,
    IDataProtectionProvider dataProtection,
    IOptions<BitcoinOptions> bitcoin)
{
    /// <summary>Addresses shown in a preview (project.md §4.2: "the first N").</summary>
    public const int PreviewCount = 10;

    /// <summary>Throws <see cref="PayoutKeyRejectedException"/>, whose message is safe to show.</summary>
    public OnchainPayoutPreview Preview(string? input)
    {
        var key = OnchainPayoutKey.Parse(input, bitcoin.Value.GetNetwork());
        return new OnchainPayoutPreview(key.ScriptType, KeyId(key.Sha256), key.ReceiveAddresses(0, PreviewCount));
    }

    /// <summary>
    /// Queues the store for <paramref name="input"/>. Submitting the same key twice queues it once.
    /// Choosing which key checkout uses is the signed payout config's job (payments.md, #86, #87).
    /// </summary>
    public async Task<OnchainPayoutPreview> SubmitAsync(Guid developerId, string? input, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        var key = OnchainPayoutKey.Parse(input, bitcoin.Value.GetNetwork());
        if (!await db.Developers.AnyAsync(d => d.Id == developerId, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"No developer {developerId}.");
        }

        var payload = JsonSerializer.Serialize(new ProvisionOnchainStoreJob.Payload(
            developerId,
            dataProtection.CreateProtector(ProvisionOnchainStoreJob.PayloadPurpose).Protect(key.Descriptor)));
        await jobs.ScheduleAsync(
            ProvisionOnchainStoreJob.Type,
            payload,
            dedupeKey: $"payout:onchain-store:{developerId:N}:{key.Sha256}",
            correlationId: correlationId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new OnchainPayoutPreview(key.ScriptType, KeyId(key.Sha256), key.ReceiveAddresses(0, PreviewCount));
    }

    public async Task<IReadOnlyList<OnchainPayoutStoreSummary>> StoresAsync(Guid developerId, CancellationToken cancellationToken = default) =>
        (await db.OnchainPayoutStores
            .Where(s => s.DeveloperId == developerId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false))
        .Select(s => new OnchainPayoutStoreSummary(s.BtcpayStoreId, s.ScriptType, KeyId(s.DescriptorSha256), s.CreatedAt))
        .ToList();

    /// <summary>A short, non-secret label for a key: the start of its hash.</summary>
    public static string KeyId(string sha256) => sha256[..16];
}
