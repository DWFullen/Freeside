using System.Text.RegularExpressions;
using Freeside.Core.Bitcoin;
using Freeside.Core.Ledger;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Payments.Lnurl;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>A payout config refused at submission. The message is safe to show the developer.</summary>
public sealed class PayoutConfigRejectedException : Exception
{
    public PayoutConfigRejectedException()
    {
    }

    public PayoutConfigRejectedException(string message)
        : base(message)
    {
    }

    public PayoutConfigRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A developer's verified payout plan, or why there isn't one.</summary>
public sealed record PayoutVerification(DeveloperRailPlan? Plan, string? Refusal, string? EventId)
{
    public static PayoutVerification Refused(string reason, string? eventId = null) => new(null, reason, eventId);
}

/// <summary>A public view of a developer's payout chain (payments.md §7.2). Never a payload.</summary>
public sealed record PayoutTransparency(string? Nip05, string? PubKey, DateTimeOffset? BindingSince, string? ActiveEventJson, string? PendingEventJson, IReadOnlyList<string> Chain, bool Frozen);

/// <summary>
/// Signed payout configs (#87; payments.md §3 to §6). Submission checks the signature, the
/// binding, the live NIP-05 pin, the chain and the P4 delay, publishes the commitment and only
/// then stores the config. Checkout re-checks everything from the stored event and payload
/// before building a plan, and refuses the sale with no failover when anything is off (§4.3).
/// </summary>
public sealed partial class PayoutConfigs(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    Nip05Resolver pins,
    IServiceProvider services,
    IDataProtectionProvider dataProtection,
    IOptions<BitcoinOptions> bitcoin,
    IOptionsMonitor<SignedPayoutOptions> options,
    TimeProvider time,
    ILogger<PayoutConfigs> logger)
{
    public const string SubjectType = "payout-config";
    public const string Frozen = "payout.frozen";
    public const string Unfrozen = "payout.unfrozen";
    public const string Accepted = "payout.config-accepted";
    public const string VerificationFailed = "payout.verification-failed";
    public const string ChangeCancelled = "payout.change-cancelled";
    public const string ChangesLocked = "payout.changes-locked";
    public const string ChangesUnlocked = "payout.changes-unlocked";
    public const string ChangePendingMessageType = "payout.change-pending";

    private const string _cancelPurpose = "Freeside.Payouts.CancelChange.v1";

    /// <summary>The notice for a payout change waiting out its delay (#86; payments.md §3.4 step 4).</summary>
    public sealed record ChangePending(Guid DeveloperId, string EventId, long Seq, DateTimeOffset NotBefore, string CancelUrl);

    private const string _payloadPurpose = "Freeside.Payouts.SignedConfig.v1";

    /// <summary>
    /// Records a developer's NIP-05 binding (payments.md §5.1). <paramref name="approvedBy"/> is
    /// <c>onboarding</c> for the first, or an operator for a change (#76 adds old-key endorsement).
    /// </summary>
    public async Task BindAsync(Guid developerId, string nip05, string pubKey, string? approvedBy, string correlationId, CancellationToken cancellationToken = default)
    {
        if (!Nip05Identifier.TryParse(nip05, out _) || !NostrEvent.IsHex(pubKey, 32))
        {
            throw new PayoutConfigRejectedException("That isn't a NIP-05 identifier and a 32-byte hex public key.");
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                db.PayoutBindings.Add(new PayoutBindingRecord
                {
                    DeveloperId = developerId,
                    Nip05 = nip05,
                    PubKey = pubKey,
                    ApprovedBy = approvedBy,
                    CreatedAt = time.GetUtcNow(),
                    CorrelationId = correlationId,
                });
                await ledger.AppendAsync(Entry(developerId, "payout.binding-added", approvedBy is null ? "pending" : "approved", $"{nip05} {pubKey}", correlationId), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accepts a signed config (payments.md §3.4 step 2 and 3). Throws <see cref="PayoutConfigRejectedException"/>.</summary>
    public async Task<string> SubmitAsync(Guid developerId, string payloadJson, string eventJson, string correlationId, CancellationToken cancellationToken = default)
    {
        PayoutPayload payload;
        NostrEvent commitment;
        try
        {
            payload = PayoutPayload.Parse(payloadJson);
            commitment = NostrEvent.Parse(eventJson);
        }
        catch (FormatException ex)
        {
            throw new PayoutConfigRejectedException(ex.Message, ex);
        }

        if (await FrozenAsync(developerId, cancellationToken).ConfigureAwait(false) || await ChangesLockedAsync(developerId, cancellationToken).ConfigureAwait(false))
        {
            throw new PayoutConfigRejectedException("Payout changes are locked pending a review.");
        }

        var problem = await CheckAsync(developerId, payload, commitment, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            throw new PayoutConfigRejectedException(Describe(problem));
        }

        var accounts = CheckAccounts(payload);
        var settings = options.CurrentValue;
        var now = time.GetUtcNow();
        var latest = await db.PayoutConfigs.AsNoTracking().Where(c => c.DeveloperId == developerId)
            .OrderByDescending(c => c.Seq).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (payload.Seq != (latest?.Seq ?? 0) + 1 || payload.Prev != (latest?.EventId ?? ""))
        {
            throw new PayoutConfigRejectedException($"This config must be seq {(latest?.Seq ?? 0) + 1} and name the current config as prev.");
        }

        // The P4 delay is inside the signature. A developer's first config has nothing to redirect.
        var notBefore = DateTimeOffset.FromUnixTimeSeconds(payload.NotBefore);
        if (latest is not null && notBefore < now + settings.ChangeDelay)
        {
            throw new PayoutConfigRejectedException($"not_before must be at least {settings.ChangeDelay.Ticks / TimeSpan.TicksPerHour} hours from now.");
        }

        var pin = await pins.CheckAsync(Identifier(payload.Nip05), payload.PubKey, cancellationToken).ConfigureAwait(false);
        if (pin.Status != PinStatus.Match || pin.Stale)
        {
            throw new PayoutConfigRejectedException($"{payload.Nip05} doesn't serve this key right now. Check /.well-known/nostr.json on your site.");
        }

        var relays = services.GetService(typeof(INostrRelays)) as INostrRelays
            ?? throw new PayoutConfigRejectedException("Payout configs can't be accepted right now (no relays are configured).");
        var oks = await relays.PublishAsync(commitment, cancellationToken).ConfigureAwait(false);
        if (oks < settings.MinRelayOks)
        {
            LogRelays(logger, developerId, oks, settings.MinRelayOks);
            throw new PayoutConfigRejectedException("Not enough relays accepted the commitment. Nothing was changed; please try again.");
        }

        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    db.PayoutConfigs.Add(new PayoutConfigRecord
                    {
                        DeveloperId = developerId,
                        Seq = payload.Seq,
                        EventId = commitment.Id,
                        EventJson = commitment.ToJson(),
                        PayloadProtected = dataProtection.CreateProtector(_payloadPurpose).Protect(payload.Json),
                        PayloadSha256 = payload.Sha256,
                        NotBefore = notBefore,
                        CreatedAt = now,
                        CorrelationId = correlationId,
                    });
                    await ledger.AppendAsync(Entry(developerId, Accepted, $"seq {payload.Seq}", $"event {commitment.Id}, active from {notBefore:O}", correlationId), ct).ConfigureAwait(false);
                    if (latest is not null)
                    {
                        // Every verified channel gets a notice with a cancel link (§3.4 step 4). The link only cancels.
                        var outbox = (Core.Messaging.IOutbox)services.GetService(typeof(Core.Messaging.IOutbox))!;
                        outbox.Add(ChangePendingMessageType, System.Text.Json.JsonSerializer.Serialize(new ChangePending(developerId, commitment.Id, payload.Seq, notBefore, CancelUrl(developerId, commitment.Id))), correlationId);
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            throw new PayoutConfigRejectedException("Another payout change was accepted at the same time. Reload and sign again.", ex);
        }

        // The signed descriptor needs its watch-only store (#83); queueing it twice is harmless.
        var intake = (OnchainPayoutIntake)services.GetService(typeof(OnchainPayoutIntake))!;
        await intake.SubmitAsync(developerId, accounts.Descriptor, correlationId, cancellationToken).ConfigureAwait(false);
        return commitment.Id;
    }

    /// <summary>
    /// Checkout's check (payments.md §4.1 steps 1 to 6): the active config, its signature and
    /// hash, the environment, the binding, the live pin and the freeze, then the plan. Every
    /// refusal is a ledger row and a log line for the developer and ops; none fails over.
    /// </summary>
    public async Task<PayoutVerification> VerifyAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var result = await VerifyCoreAsync(developerId, cancellationToken).ConfigureAwait(false);
        if (result.Refusal is { } reason)
        {
            LogRefused(logger, developerId, reason);
            await ledger.AppendAsync(Entry(developerId, VerificationFailed, null, reason, "checkout-" + Guid.NewGuid().ToString("N")), cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<bool> FrozenAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var subject = developerId.ToString("D");
        var last = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && (e.EntryType == Frozen || e.EntryType == Unfrozen))
            .OrderByDescending(e => e.Id)
            .Select(e => e.EntryType)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return last == Frozen;
    }

    /// <summary>Freezes or unfreezes a developer's checkout (§6.3). Only an operator unfreezes.</summary>
    public async Task SetFrozenAsync(Guid developerId, bool frozen, string actor, string reason, CancellationToken cancellationToken = default)
    {
        if (await FrozenAsync(developerId, cancellationToken).ConfigureAwait(false) == frozen)
        {
            return;
        }

        if (frozen)
        {
            LogFrozen(logger, developerId, reason);
        }

        await ledger.AppendAsync(Entry(developerId, frozen ? Frozen : Unfrozen, null, reason, $"payout-{(frozen ? "freeze" : "unfreeze")}-{Guid.NewGuid():N}", actor), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Developers with a binding, and their keys: what the relay watcher looks for.</summary>
    public async Task<IReadOnlyList<(Guid DeveloperId, string PubKey)>> WatchedAsync(CancellationToken cancellationToken = default) =>
        (await db.PayoutBindings.AsNoTracking().Where(b => b.ApprovedBy != null)
            .GroupBy(b => b.DeveloperId)
            .Select(g => g.OrderByDescending(b => b.Id).First())
            .ToListAsync(cancellationToken).ConfigureAwait(false))
        .Select(b => (b.DeveloperId, b.PubKey))
        .ToList();

    /// <summary>The platform's chain for a developer, oldest first: (seq, event).</summary>
    public async Task<IReadOnlyList<(long Seq, NostrEvent Event)>> ChainAsync(Guid developerId, CancellationToken cancellationToken = default) =>
        (await db.PayoutConfigs.AsNoTracking().Where(c => c.DeveloperId == developerId).OrderBy(c => c.Seq)
            .Select(c => new { c.Seq, c.EventJson }).ToListAsync(cancellationToken).ConfigureAwait(false))
        .Select(c => (c.Seq, NostrEvent.Parse(c.EventJson)))
        .ToList();

    public async Task<PayoutTransparency> TransparencyAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var binding = await ActiveBindingAsync(developerId, cancellationToken).ConfigureAwait(false);
        var configs = await db.PayoutConfigs.AsNoTracking().Where(c => c.DeveloperId == developerId).OrderBy(c => c.Seq)
            .Select(c => new { c.EventId, c.EventJson, c.NotBefore }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var cancelled = await CancelledAsync(developerId, cancellationToken).ConfigureAwait(false);
        var active = configs.LastOrDefault(c => c.NotBefore <= now && !cancelled.Contains(c.EventId));
        var pending = configs.LastOrDefault(c => c.NotBefore > now && !cancelled.Contains(c.EventId));
        return new PayoutTransparency(binding?.Nip05, binding?.PubKey, binding?.CreatedAt, active?.EventJson, pending?.EventJson,
            [.. configs.Select(c => c.EventId)], await FrozenAsync(developerId, cancellationToken).ConfigureAwait(false));
    }

    private async Task<PayoutVerification> VerifyCoreAsync(Guid developerId, CancellationToken cancellationToken)
    {
        // Step 1: the active config is computed: the highest seq whose not_before has passed.
        var now = time.GetUtcNow();
        var cancelled = await CancelledAsync(developerId, cancellationToken).ConfigureAwait(false);
        var record = await db.PayoutConfigs.AsNoTracking()
            .Where(c => c.DeveloperId == developerId && c.NotBefore <= now && !cancelled.Contains(c.EventId))
            .OrderByDescending(c => c.Seq)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return PayoutVerification.Refused("no-config");
        }

        PayoutPayload payload;
        NostrEvent commitment;
        try
        {
            payload = PayoutPayload.Parse(dataProtection.CreateProtector(_payloadPurpose).Unprotect(record.PayloadProtected));
            commitment = NostrEvent.Parse(record.EventJson);
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            return PayoutVerification.Refused("unreadable", record.EventId);
        }

        // Steps 2 and 3: the signature, the hash, the environment, the binding; and the row agrees.
        if (commitment.Id != record.EventId || payload.Seq != record.Seq || DateTimeOffset.FromUnixTimeSeconds(payload.NotBefore) != record.NotBefore)
        {
            return PayoutVerification.Refused("row-mismatch", record.EventId);
        }

        if (await CheckAsync(developerId, payload, commitment, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return PayoutVerification.Refused(problem, record.EventId);
        }

        // Step 4: the live pin.
        var pin = await pins.CheckAsync(Identifier(payload.Nip05), payload.PubKey, cancellationToken).ConfigureAwait(false);
        if (pin.Status != PinStatus.Match)
        {
            return PayoutVerification.Refused("pin-" + pin.Reason, record.EventId);
        }

        // Step 5: the relay watcher's freeze.
        if (await FrozenAsync(developerId, cancellationToken).ConfigureAwait(false))
        {
            return PayoutVerification.Refused("frozen", record.EventId);
        }

        // Step 6: the plan, from the signed payload only.
        var key = OnchainPayoutKey.Parse(payload.AccountFor(RailId.BtcpayOnchain), bitcoin.Value.GetNetwork());
        var store = await db.OnchainPayoutStores.AsNoTracking()
            .Where(s => s.DeveloperId == developerId && s.DescriptorSha256 == key.Sha256)
            .OrderByDescending(s => s.CreatedAt).Select(s => s.BtcpayStoreId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (store is null)
        {
            return PayoutVerification.Refused("store-not-ready", record.EventId);
        }

        RailChoice Choice(string rail) => rail == RailId.BtcpayOnchain.Value
            ? new RailChoice(RailId.BtcpayOnchain, store)
            : new RailChoice(new RailId(rail), payload.AccountFor(new RailId(rail))!);
        var plan = new DeveloperRailPlan(
            developerId.ToString("D"),
            [.. payload.OnChainPriority.Select(Choice)],
            [.. payload.LightningPriority.Select(Choice)]);
        return new PayoutVerification(plan, null, record.EventId);
    }

    /// <summary>§4.1 steps 2 and 3: null when the event and payload are a valid pair for this developer here.</summary>
    private async Task<string?> CheckAsync(Guid developerId, PayoutPayload payload, NostrEvent commitment, CancellationToken cancellationToken)
    {
        if (PayoutCommitment.Problem(commitment, payload) is { } problem)
        {
            return problem;
        }

        if (payload.Host != options.CurrentValue.Host)
        {
            return "wrong-host";
        }

        if (payload.Network != bitcoin.Value.Network)
        {
            return "wrong-network";
        }

        if (payload.Developer != developerId.ToString("D"))
        {
            return "wrong-developer";
        }

        var binding = await ActiveBindingAsync(developerId, cancellationToken).ConfigureAwait(false);
        if (binding is null)
        {
            return "no-binding";
        }

        return binding.Nip05 == payload.Nip05 && binding.PubKey == payload.PubKey ? null : "binding-mismatch";
    }

    /// <summary>
    /// The developer's registered Nostr key, if its NIP-05 pin serves it live right now (no stale
    /// pin): what other things the developer signs, such as build manifests (#107), are checked
    /// against. Null with a reason the developer can act on otherwise.
    /// </summary>
    public async Task<(string? PubKey, string? Refusal)> CurrentKeyAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var binding = await ActiveBindingAsync(developerId, cancellationToken).ConfigureAwait(false);
        if (binding is null)
        {
            return (null, Describe("no-binding"));
        }

        var pin = await pins.CheckAsync(Identifier(binding.Nip05), binding.PubKey, cancellationToken).ConfigureAwait(false);
        return pin.Status == PinStatus.Match && !pin.Stale
            ? (binding.PubKey, null)
            : (null, $"{binding.Nip05} doesn't serve your registered key right now ({pin.Reason}). Check /.well-known/nostr.json on your site.");
    }

    /// <summary>The canonical host signed things name (D18).</summary>
    public string? Host => options.CurrentValue.Host;

    private Task<PayoutBindingRecord?> ActiveBindingAsync(Guid developerId, CancellationToken cancellationToken) =>
        db.PayoutBindings.AsNoTracking()
            .Where(b => b.DeveloperId == developerId && b.ApprovedBy != null)
            .OrderByDescending(b => b.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private (string Descriptor, string? Handle) CheckAccounts(PayoutPayload payload)
    {
        string descriptor;
        try
        {
            descriptor = OnchainPayoutKey.Parse(payload.AccountFor(RailId.BtcpayOnchain), bitcoin.Value.GetNetwork()).Descriptor;
        }
        catch (PayoutKeyRejectedException ex)
        {
            throw new PayoutConfigRejectedException("The btcpay-onchain account: " + ex.Message, ex);
        }

        if (payload.AccountFor(RailId.LnurlVerify) is { } address && !LightningAddress.TryParse(address, allowLoopback: false, out _))
        {
            throw new PayoutConfigRejectedException("The lnurl-verify account isn't a Lightning Address.");
        }

        var handle = payload.AccountFor(RailId.Strike);
        if (handle is not null && !StrikeHandle().IsMatch(handle))
        {
            throw new PayoutConfigRejectedException("The strike account isn't a Strike handle.");
        }

        return (descriptor, handle);
    }

    private static Nip05Identifier Identifier(string value) =>
        Nip05Identifier.TryParse(value, out var identifier) ? identifier! : throw new FormatException("Not a NIP-05 identifier.");

    private static string Describe(string problem) => problem switch
    {
        "wrong-kind" => "That isn't a payout commitment event.",
        "bad-signature" => "The signature doesn't verify.",
        "key-mismatch" => "The event is signed by a different key than the config names.",
        "hash-mismatch" => "The event commits to a different config than the one submitted.",
        "tag-mismatch" => "The event's tags don't match the config.",
        "wrong-host" => "The config is signed for a different site.",
        "wrong-network" => "The config is for a different Bitcoin network.",
        "wrong-developer" => "The config names a different developer.",
        "no-binding" => "Register your Nostr key and NIP-05 identifier first.",
        "binding-mismatch" => "The config's NIP-05 identifier or key isn't the one registered for you.",
        _ => "The config was refused.",
    };

    /// <summary>
    /// Cancels a change still waiting out its delay (#86; payments.md §3.4 step 5). Needs a passkey
    /// step-up or the cancel link, never the Nostr key, which may be what was stolen. Cancelling
    /// also locks further changes until an operator reviews them. Returns false when there was
    /// nothing pending to cancel.
    /// </summary>
    public async Task<bool> CancelPendingAsync(Guid developerId, string eventId, string actor, string correlationId, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var cancelled = await CancelledAsync(developerId, cancellationToken).ConfigureAwait(false);
        var pending = await db.PayoutConfigs.AsNoTracking()
            .AnyAsync(c => c.DeveloperId == developerId && c.EventId == eventId && c.NotBefore > now, cancellationToken).ConfigureAwait(false);
        if (!pending || cancelled.Contains(eventId))
        {
            return false;
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                await ledger.AppendAsync(Entry(developerId, ChangeCancelled, eventId, "cancelled before it took effect", correlationId, actor), ct).ConfigureAwait(false);
                if (!await ChangesLockedAsync(developerId, ct).ConfigureAwait(false))
                {
                    await ledger.AppendAsync(Entry(developerId, ChangesLocked, null, $"change {eventId} cancelled", correlationId, actor), ct).ConfigureAwait(false);
                }
            },
            cancellationToken).ConfigureAwait(false);
        LogCancelled(logger, developerId, eventId, actor);
        return true;
    }

    /// <summary>The developer and event a cancel link names, or null when it's forged.</summary>
    public (Guid DeveloperId, string EventId)? ReadCancelToken(string? token)
    {
        try
        {
            var value = dataProtection.CreateProtector(_cancelPurpose).Unprotect(token ?? "");
            var dot = value.IndexOf('.', StringComparison.Ordinal);
            return dot > 0 && Guid.TryParseExact(value[..dot], "N", out var developerId) ? (developerId, value[(dot + 1)..]) : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Lifts the lock a cancellation set, after a person reviewed it.</summary>
    public async Task UnlockChangesAsync(Guid developerId, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        if (await ChangesLockedAsync(developerId, cancellationToken).ConfigureAwait(false))
        {
            await ledger.AppendAsync(Entry(developerId, ChangesUnlocked, null, reason, $"payout-unlock-{Guid.NewGuid():N}", operatorId), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> ChangesLockedAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var subject = developerId.ToString("D");
        var last = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && (e.EntryType == ChangesLocked || e.EntryType == ChangesUnlocked))
            .OrderByDescending(e => e.Id).Select(e => e.EntryType)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return last == ChangesLocked;
    }

    private Task<List<string>> CancelledAsync(Guid developerId, CancellationToken cancellationToken)
    {
        var subject = developerId.ToString("D");
        return db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == SubjectType && e.SubjectId == subject && e.EntryType == ChangeCancelled && e.NextState != null)
            .Select(e => e.NextState!)
            .ToListAsync(cancellationToken);
    }

    private string CancelUrl(Guid developerId, string eventId)
    {
        // No expiry in the token: cancelling only works while the change is pending, which CancelPendingAsync checks.
        var token = dataProtection.CreateProtector(_cancelPurpose).Protect($"{developerId:N}.{eventId}");
        return $"https://{options.CurrentValue.Host}/payouts/cancel?t={Uri.EscapeDataString(token)}";
    }

    private LedgerEntry Entry(Guid developerId, string entryType, string? nextState, string? reason, string correlationId, string actor = "system") => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = entryType,
        SubjectType = SubjectType,
        SubjectId = developerId.ToString("D"),
        NextState = nextState,
        Source = "payout-config",
        Actor = actor,
        Reason = reason,
        CorrelationId = correlationId,
    };

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex StrikeHandle();

    [LoggerMessage(Level = LogLevel.Critical, Message = "Payout config check failed for developer {DeveloperId}: {Reason}. Their checkout is refused, with no failover (payments.md §4.3).")]
    private static partial void LogRefused(ILogger logger, Guid developerId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Developer {DeveloperId}'s pending payout change {EventId} was cancelled by {Actor}; further changes are locked for review.")]
    private static partial void LogCancelled(ILogger logger, Guid developerId, string eventId, string actor);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Developer {DeveloperId}'s checkout is frozen: {Reason}.")]
    private static partial void LogFrozen(ILogger logger, Guid developerId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Payout config for developer {DeveloperId}: {Oks} relays accepted, {Needed} needed. Refused.")]
    private static partial void LogRelays(ILogger logger, Guid developerId, int oks, int needed);
}
