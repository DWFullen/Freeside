using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Fees;

/// <summary>
/// Developers' fee accounts (#109; project.md §4.4). A balance is always replayed from the
/// ledger, never stored. Every credit is an idempotent ledger row: the same listing fee, top-up
/// or refund credits once however often it is reported.
/// </summary>
public sealed class FeeAccounts(FreesideDbContext db, ILedgerWriter ledger, TimeProvider time)
{
    /// <summary>D2: $100, credited to the fee account as prepaid fees.</summary>
    public static readonly Money ListingFee = new(10_000, Currency.Usd);

    /// <summary>The account as the ledger stands now.</summary>
    public async Task<FeeAccount> GetAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var subject = developerId.ToString("D");
        var rows = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == FeeEntries.Subject && e.SubjectId == subject)
            .OrderBy(e => e.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return FeeAccount.From(rows);
    }

    /// <summary>The statement for one UTC calendar month (#115), from the ledger.</summary>
    public async Task<FeeStatement> StatementAsync(Guid developerId, DateOnly month, CancellationToken cancellationToken = default)
    {
        var subject = developerId.ToString("D");
        var rows = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == FeeEntries.Subject && e.SubjectId == subject)
            .OrderBy(e => e.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return FeeStatement.For(rows, month);
    }

    /// <summary>Credits a paid listing fee (#110). Returns false if this title's fee was already credited.</summary>
    public Task<bool> CreditListingFeeAsync(Guid developerId, Guid titleId, string source, string? sourceEventId, string correlationId, CancellationToken cancellationToken = default) =>
        TryAppendAsync(Entry(developerId, FeeEntries.ListingCredited, ListingFee, $"fee:listing:{titleId}:credited", source, sourceEventId, $"listing fee for title {titleId}", correlationId), cancellationToken);

    /// <summary>Credits a prepaid-pool top-up at its invoice's locked rate (#111).</summary>
    public Task<bool> CreditTopUpAsync(Guid developerId, Guid topUpId, Money usd, string source, string? sourceEventId, string correlationId, CancellationToken cancellationToken = default)
    {
        RequirePositiveUsd(usd);
        return TryAppendAsync(Entry(developerId, FeeEntries.PoolToppedUp, usd, $"fee:topup:{topUpId}:credited", source, sourceEventId, $"top-up {topUpId}", correlationId), cancellationToken);
    }

    /// <summary>Credits back a refunded order's fee (project.md §4.7).</summary>
    public Task<bool> CreditBackAsync(Guid developerId, Guid orderId, Money fee, string actor, string reason, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fee);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        RequirePositiveUsd(fee);
        return TryAppendAsync(Entry(developerId, FeeEntries.CreditedBack, fee, FeeEntries.OrderKey(orderId, "credited-back"), "refund", null, reason, correlationId, actor), cancellationToken);
    }

    /// <summary>
    /// Records paying back unused prepaid credit when a developer's account has closed (project.md
    /// §4.4; counsel to review, §6). This is the only way prepaid credit leaves the account other
    /// than fees (P2): it can't pay refunds, buyers or anyone else, and it can't move to another
    /// developer. An operator sends the money from the platform treasury to an address the
    /// developer supplies (AGENTS.md invariant 11), then records it here with its reference.
    /// </summary>
    /// <returns>The amount recorded.</returns>
    public async Task<Money> RecordClosureRefundAsync(Guid developerId, string operatorId, string paymentReference, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentReference);
        var status = await db.Developers.AsNoTracking().Where(d => d.Id == developerId).Select(d => (Core.Catalog.DeveloperStatus?)d.Status)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (status != Core.Catalog.DeveloperStatus.Closed)
        {
            throw new PoolSpendRefusedException("Prepaid credit is paid back only after the developer's account has closed (P2).");
        }

        var account = await GetAsync(developerId, cancellationToken).ConfigureAwait(false);
        if (account.HeldMinor > 0 || account.InFlightMinor > 0)
        {
            throw new PoolSpendRefusedException("Wait until open checkouts and debits have finished.");
        }

        if (account.PrepaidMinor <= 0)
        {
            throw new PoolSpendRefusedException("There is no unused prepaid credit to pay back.");
        }

        var amount = new Money(account.PrepaidMinor, Currency.Usd);
        if (!await TryAppendAsync(Entry(developerId, FeeEntries.PoolRefunded, amount, $"fee:closure:{developerId}:refunded", "operator", paymentReference,
            "unused prepaid credit paid back at account closure", correlationId, operatorId), cancellationToken).ConfigureAwait(false))
        {
            throw new PoolSpendRefusedException("This account's closure refund is already recorded.");
        }

        return amount;
    }

    internal static void RequirePositiveUsd(Money usd)
    {
        ArgumentNullException.ThrowIfNull(usd);
        if (usd.Currency != Currency.Usd || usd.MinorUnits <= 0)
        {
            throw new ArgumentException("Fee accounts move positive USD amounts (project.md D13).", nameof(usd));
        }
    }

    internal LedgerEntry Entry(Guid developerId, string entryType, Money usd, string key, string source, string? sourceEventId, string? reason, string correlationId, string actor = "system") => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = entryType,
        SubjectType = FeeEntries.Subject,
        SubjectId = developerId.ToString("D"),
        FiatAmount = usd,
        Source = source,
        SourceEventId = sourceEventId,
        Actor = actor,
        Reason = reason,
        CorrelationId = correlationId,
        IdempotencyKey = key,
    };

    internal async Task<bool> TryAppendAsync(LedgerEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            await ledger.AppendAsync(entry, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DuplicateLedgerEntryException)
        {
            return false;
        }
    }
}

/// <summary>An attempt to spend prepaid credit on something other than fees (project.md P2).</summary>
public sealed class PoolSpendRefusedException : Exception
{
    public PoolSpendRefusedException()
    {
    }

    public PoolSpendRefusedException(string message)
        : base(message)
    {
    }

    public PoolSpendRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
