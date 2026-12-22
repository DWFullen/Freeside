using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Core.Orders;
using Freeside.Infrastructure.Checkout;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Npgsql;

namespace Freeside.Infrastructure.Library;

public enum ClaimCodeState
{
    /// <summary>Added to an account: from then on the purchase opens through the account's sign-ins.</summary>
    Attached = 1,

    /// <summary>Replaced by a new code (the old one leaked or was lost track of); it opens nothing.</summary>
    Replaced = 2,
}

/// <summary>
/// What happened to a claim code after it was issued. At most one row per code, never changed: a
/// code is consumed once. Entitlements keep the holder they were granted to (P3, invariant 7);
/// these rows only decide which codes still open them.
/// </summary>
public sealed class ClaimCodeRecord
{
    public string TokenHash { get; set; } = "";

    public ClaimCodeState State { get; set; }

    public Guid? AccountId { get; set; }

    public string? ReplacedBy { get; set; }

    public DateTimeOffset At { get; set; }
}

internal sealed class ClaimCodeConfiguration : IEntityTypeConfiguration<ClaimCodeRecord>
{
    public void Configure(EntityTypeBuilder<ClaimCodeRecord> entity)
    {
        entity.ToTable("claim_code_states", t =>
        {
            t.HasCheckConstraint("ck_claim_code_states_state", "state IN ('Attached', 'Replaced')");
            t.HasCheckConstraint("ck_claim_code_states_target", "(state = 'Attached' AND account_id IS NOT NULL AND replaced_by IS NULL) OR (state = 'Replaced' AND replaced_by IS NOT NULL AND account_id IS NULL)");
        });
        entity.HasKey(c => c.TokenHash);
        entity.Property(c => c.TokenHash).HasMaxLength(64).IsFixedLength();
        entity.Property(c => c.ReplacedBy).HasMaxLength(64).IsFixedLength();
        entity.Property(c => c.State).HasConversion<string>().HasMaxLength(16);
        entity.HasIndex(c => c.AccountId);
        entity.HasIndex(c => c.ReplacedBy);
    }
}

/// <summary>Why a claim code can't be used. <see cref="Exception.Message"/> is safe to show.</summary>
public sealed class ClaimCodeRefusedException : Exception
{
    public ClaimCodeRefusedException()
    {
    }

    public ClaimCodeRefusedException(string message)
        : base(message)
    {
    }

    public ClaimCodeRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Guest claim codes after checkout (#98; AGENTS.md §5.1). A code is recoverable through the
/// channel the buyer picks: keep the code itself, or add it to an account, after which any of the
/// account's sign-ins (email link, passkey, Nostr) opens the purchase. No email is kept for guests
/// (invariant 10). A code can be replaced by a new one, which revokes the old. Each change is a
/// ledger row.
/// </summary>
public sealed class ClaimCodes(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, TimeProvider time)
{
    public const string EntryType = "claim.code";
    public const string SubjectType = "claim-code";

    /// <summary>The most holders one request resolves to, so a long chain can't make a huge query.</summary>
    public const int MaxHolders = 128;

    private const string _unknown = "That claim code doesn't match a purchase.";

    /// <summary>Reads a typed code: 256 bits as base64url, so 43 characters (some tolerance either way).</summary>
    public static EntitlementHolder? Parse(string? code)
    {
        var trimmed = (code ?? "").Trim();
        return trimmed.Length is >= 40 and <= 64 && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? EntitlementHolder.ForClaimTokenHash(ClaimTokens.Hash(trimmed))
            : null;
    }

    /// <summary>
    /// Every holder a request owns through: the account, codes added to it, the browser's codes that
    /// are still live, and the codes each of those replaced.
    /// </summary>
    public async Task<IReadOnlyList<EntitlementHolder>> HoldersAsync(Guid? accountId, IReadOnlyCollection<EntitlementHolder> guest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(guest);
        var seeds = guest.Where(h => h.Kind == HolderKind.ClaimToken).Select(h => h.Id).Distinct().ToArray();
        if (seeds.Length > 0)
        {
            var consumed = await db.Set<ClaimCodeRecord>().AsNoTracking()
                .Where(c => seeds.Contains(c.TokenHash))
                .Select(c => c.TokenHash)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            seeds = [.. seeds.Except(consumed)];
        }

        var hashes = await db.Database.SqlQuery<string>($"""
            WITH RECURSIVE owned(hash) AS (
                SELECT unnest({seeds}::text[])
                UNION
                SELECT token_hash::text FROM claim_code_states WHERE state = 'Attached' AND account_id = {accountId}
                UNION
                SELECT c.token_hash::text FROM claim_code_states c JOIN owned o ON c.replaced_by = o.hash
            )
            SELECT hash AS "Value" FROM owned LIMIT {MaxHolders}
            """).ToListAsync(cancellationToken).ConfigureAwait(false);

        var holders = new List<EntitlementHolder>(hashes.Count + 1);
        if (accountId is { } account)
        {
            holders.Add(EntitlementHolder.ForAccount(account));
        }

        holders.AddRange(hashes.Select(EntitlementHolder.ForClaimTokenHash));
        return holders;
    }

    /// <summary>Whether a code opens anything: it belongs to an order or replaced one, and hasn't been consumed.</summary>
    public async Task<bool> IsLiveAsync(EntitlementHolder holder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(holder);
        if (holder.Kind != HolderKind.ClaimToken)
        {
            return false;
        }

        return !await db.Set<ClaimCodeRecord>().AnyAsync(c => c.TokenHash == holder.Id, cancellationToken).ConfigureAwait(false)
            && (await db.Orders.AnyAsync(o => o.HolderKind == HolderKind.ClaimToken && o.HolderId == holder.Id, cancellationToken).ConfigureAwait(false)
                || await db.Set<ClaimCodeRecord>().AnyAsync(c => c.ReplacedBy == holder.Id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Adds a live code to an account. The code stops working on its own; the account opens it.</summary>
    public Task AttachAsync(EntitlementHolder code, Guid accountId, CancellationToken cancellationToken = default) =>
        ConsumeAsync(code, new ClaimCodeRecord { State = ClaimCodeState.Attached, AccountId = accountId }, "account:" + accountId.ToString("D"), cancellationToken);

    /// <summary>Replaces a live code with a new one, shown once. The old code opens nothing from then on.</summary>
    public async Task<string> ReplaceAsync(EntitlementHolder code, CancellationToken cancellationToken = default)
    {
        var fresh = ClaimTokens.New();
        await ConsumeAsync(code, new ClaimCodeRecord { State = ClaimCodeState.Replaced, ReplacedBy = ClaimTokens.Hash(fresh) }, "guest", cancellationToken).ConfigureAwait(false);
        return fresh;
    }

    private async Task ConsumeAsync(EntitlementHolder code, ClaimCodeRecord record, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    if (!await IsLiveAsync(code, ct).ConfigureAwait(false))
                    {
                        throw new ClaimCodeRefusedException(_unknown);
                    }

                    var now = time.GetUtcNow();
                    record.TokenHash = code.Id;
                    record.At = now;
                    db.Add(record);
                    await ledger.AppendAsync(new LedgerEntry
                    {
                        OccurredAt = now,
                        EntryType = EntryType,

                        // The hash, never the code; it is what entitlements and orders already carry.
                        SubjectType = SubjectType,
                        SubjectId = code.Id,
                        PreviousState = "Live",
                        NextState = record.State.ToString(),
                        Source = "library",
                        Actor = actor,
                        Reason = record.ReplacedBy is { } next ? "replaced-by:" + next : null,
                        CorrelationId = "claim-" + code.Id[..16],
                    }, ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new ClaimCodeRefusedException(_unknown, ex);
        }
    }
}
