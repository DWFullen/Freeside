using System.Text.Json;
using Freeside.Core.Bitcoin;
using Freeside.Core.Onboarding;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments.Lnurl;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NBitcoin.DataEncoders;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>What the developer enters on the payout page; the salt comes from their browser.</summary>
public sealed record PayoutDraftInput(string? StrikeHandle, string? OnchainKey, string? LightningAddress, bool StrikeFirstForLightning, string Salt);

/// <summary>A payload ready to sign, and the unsigned NIP-01 event a NIP-07 signer completes.</summary>
public sealed record PayoutDraft(string PayloadJson, string UnsignedEventJson, string Sha256, long Seq, DateTimeOffset NotBefore, IReadOnlyList<SignedRail> Rails, IReadOnlyList<string> LightningPriority, IReadOnlyList<string> OnChainPriority);

/// <summary>
/// The developer's side of payout setup (#76, #84, #88; payments.md §3.3, §5): registering the
/// Nostr key pinned by NIP-05 on their verified site, and drafting a config for their own signer.
/// The server never holds or sees the secret key. What it checks here, it checks again on submit.
/// </summary>
public sealed class PayoutSetup(
    FreesideDbContext db,
    PayoutConfigs configs,
    Nip05Resolver pins,
    ILightningAddressProbe lnurl,
    IOptions<BitcoinOptions> bitcoin,
    IOptionsMonitor<SignedPayoutOptions> options,
    TimeProvider time)
{
    /// <summary>Extra time on top of the P4 delay, so a draft is still valid after the developer takes a while to sign.</summary>
    public static readonly TimeSpan SigningMargin = TimeSpan.FromMinutes(30);

    /// <summary>The site the developer proved control of in their application (#75), or null.</summary>
    public Task<string?> SiteAsync(Guid developerId, CancellationToken cancellationToken = default) =>
        db.Set<DeveloperApplication>().AsNoTracking()
            .Where(a => a.DeveloperId == developerId && a.Status == ApplicationStatus.Approved)
            .Select(a => a.Site)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>A 32-byte hex key, from hex or a NIP-19 <c>npub</c>; null when it's neither.</summary>
    public static string? ParsePubKey(string? input)
    {
        var value = (input ?? "").Trim();
        if (NostrEvent.IsHex(value.ToLowerInvariant(), 32))
        {
            return value.ToLowerInvariant();
        }

        if (!value.StartsWith("npub1", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var encoder = Encoders.Bech32("npub");
            encoder.StrictLength = false;
            encoder.SquashBytes = true;
            var data = encoder.DecodeDataRaw(value, out _);
            return data.Length == 32 ? Convert.ToHexStringLower(data) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Registers the developer's first key (payments.md §5.1): the identifier must be on their
    /// verified site and the site must serve this key now. Changing a registered key is a payout
    /// change and goes to review (an old-key endorsement can replace the review later).
    /// </summary>
    public async Task<bool> RegisterKeyAsync(Guid developerId, string? localPart, string? pubKeyInput, string correlationId, CancellationToken cancellationToken = default)
    {
        var site = await SiteAsync(developerId, cancellationToken).ConfigureAwait(false)
            ?? throw new PayoutConfigRejectedException("Your account has no verified site. Contact support to set one up.");
        var pubKey = ParsePubKey(pubKeyInput) ?? throw new PayoutConfigRejectedException("Enter your Nostr public key as npub or 64 hex characters. Never enter your nsec.");
        var local = string.IsNullOrWhiteSpace(localPart) ? "_" : localPart.Trim().ToLowerInvariant();
        if (!Nip05Identifier.TryParse($"{local}@{site}", out var identifier))
        {
            throw new PayoutConfigRejectedException("Names may use letters, digits, '-', '_' and '.'.");
        }

        pins.Forget(identifier!);
        var pin = await pins.CheckAsync(identifier!, pubKey, cancellationToken).ConfigureAwait(false);
        if (pin.Status != PinStatus.Match || pin.Stale)
        {
            throw new PayoutConfigRejectedException($"https://{site}/.well-known/nostr.json doesn't list this key for \"{local}\" yet ({pin.Reason}).");
        }

        var current = await db.PayoutBindings.AsNoTracking().Where(b => b.DeveloperId == developerId).OrderByDescending(b => b.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (current is not null && current.Nip05 == identifier!.ToString() && current.PubKey == pubKey)
        {
            return current.ApprovedBy is not null;
        }

        var first = current is null;
        await configs.BindAsync(developerId, identifier!.ToString(), pubKey, first ? "onboarding" : null, correlationId, cancellationToken).ConfigureAwait(false);
        return first;
    }

    /// <summary>Builds the next config for the developer's signer, after checking every account.</summary>
    public async Task<PayoutDraft> DraftAsync(Guid developerId, PayoutDraftInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!NostrEvent.IsHex(input.Salt, 32))
        {
            throw new PayoutConfigRejectedException("Your browser didn't send a salt. Reload the page and try again.");
        }

        var binding = await db.PayoutBindings.AsNoTracking()
            .Where(b => b.DeveloperId == developerId && b.ApprovedBy != null)
            .OrderByDescending(b => b.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new PayoutConfigRejectedException("Register your Nostr key first.");

        string descriptor;
        try
        {
            descriptor = OnchainPayoutKey.Parse(input.OnchainKey, bitcoin.Value.GetNetwork()).Descriptor;
        }
        catch (PayoutKeyRejectedException ex)
        {
            throw new PayoutConfigRejectedException(ex.Message, ex);
        }

        var rails = new List<SignedRail> { new(RailId.BtcpayOnchain.Value, descriptor) };
        var lightning = new List<string>();
        if (!string.IsNullOrWhiteSpace(input.StrikeHandle))
        {
            rails.Add(new SignedRail(RailId.Strike.Value, input.StrikeHandle.Trim().ToLowerInvariant()));
            lightning.Add(RailId.Strike.Value);
        }

        if (!string.IsNullOrWhiteSpace(input.LightningAddress))
        {
            var address = input.LightningAddress.Trim().ToLowerInvariant();
            try
            {
                await lnurl.ProbeAsync(address, cancellationToken).ConfigureAwait(false);
            }
            catch (RailAccountRejectedException ex)
            {
                throw new PayoutConfigRejectedException($"{address} can't be used as a Lightning backup: {ex.Message}. Freeside needs a provider that supports LUD-21 verify.", ex);
            }

            rails.Add(new SignedRail(RailId.LnurlVerify.Value, address));
            if (input.StrikeFirstForLightning)
            {
                lightning.Add(RailId.LnurlVerify.Value);
            }
            else
            {
                lightning.Insert(0, RailId.LnurlVerify.Value);
            }
        }

        // Strike's directed invoices aren't known to offer on-chain yet (D8), so the wallet is the on-chain rail.
        var onchain = new List<string> { RailId.BtcpayOnchain.Value };

        var latest = await db.PayoutConfigs.AsNoTracking().Where(c => c.DeveloperId == developerId)
            .OrderByDescending(c => c.Seq).Select(c => new { c.Seq, c.EventId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var notBefore = latest is null ? now : now + options.CurrentValue.ChangeDelay + SigningMargin;
        var payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["v"] = PayoutPayload.Version,
            ["host"] = options.CurrentValue.Host ?? throw new InvalidOperationException("Payouts:Signed:Host isn't set."),
            ["network"] = bitcoin.Value.Network!,
            ["developer"] = developerId.ToString("D"),
            ["seq"] = (latest?.Seq ?? 0) + 1,
            ["prev"] = latest?.EventId ?? "",
            ["not_before"] = notBefore.ToUnixTimeSeconds(),
            ["nip05"] = binding.Nip05,
            ["pubkey"] = binding.PubKey,
            ["salt"] = input.Salt,
            ["rails"] = rails.Select(r => new Dictionary<string, string> { ["rail"] = r.Rail, ["account"] = r.Account }).ToList(),
            ["priority"] = new Dictionary<string, object> { ["lightning"] = lightning, ["onchain"] = onchain },
        });

        PayoutPayload payload;
        try
        {
            payload = PayoutPayload.Parse(payloadJson);
        }
        catch (FormatException ex)
        {
            throw new PayoutConfigRejectedException(ex.Message, ex);
        }

        var unsigned = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["pubkey"] = payload.PubKey,
            ["created_at"] = now.ToUnixTimeSeconds(),
            ["kind"] = PayoutCommitment.Kind,
            ["tags"] = PayoutCommitment.Tags(payload),
            ["content"] = "",
        });
        return new PayoutDraft(payload.Json, unsigned, payload.Sha256, payload.Seq, DateTimeOffset.FromUnixTimeSeconds(payload.NotBefore), payload.Rails, payload.LightningPriority, payload.OnChainPriority);
    }
}
