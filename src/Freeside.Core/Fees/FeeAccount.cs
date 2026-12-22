using System.Globalization;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;

namespace Freeside.Core.Fees;

/// <summary>
/// The ledger rows of a developer's fee account (project.md §4.4). Every row has subject
/// <c>fee-account</c>, the developer's ID, a non-negative USD amount, and an idempotency key that
/// names what it is about, for example <c>fee:order:{orderId}:accrued</c>.
/// </summary>
public static class FeeEntries
{
    public const string Subject = "fee-account";

    /// <summary>A sale's fee was charged (the order settled). Key <c>fee:order:{id}:accrued</c>.</summary>
    public const string Accrued = "fee.accrued";

    /// <summary>Checkout held a sale's fee (no mandate, #112). Key <c>fee:order:{id}:reserved</c>.</summary>
    public const string Reserved = "fee.reserved";

    /// <summary>The held fee was let go (the order closed unpaid). Key <c>fee:order:{id}:reservation-released</c>.</summary>
    public const string ReservationReleased = "fee.reservation-released";

    /// <summary>A refunded sale's fee was credited back (project.md §4.7). Key <c>fee:order:{id}:credited-back</c>.</summary>
    public const string CreditedBack = "fee.credited-back";

    /// <summary>A paid listing fee, credited as prepaid fees (D2). Key <c>fee:listing:{titleId}:credited</c>.</summary>
    public const string ListingCredited = "fee.listing-credited";

    /// <summary>A prepaid-pool top-up (P2). Key <c>fee:topup:{topUpId}:credited</c>.</summary>
    public const string PoolToppedUp = "fee.pool-topped-up";

    /// <summary>An ACH debit was started (#113). Key <c>fee:debit:{debitId}:initiated</c>.</summary>
    public const string DebitInitiated = "fee.debit-initiated";

    /// <summary>The debit settled: the fees it covers are paid. Key <c>fee:debit:{debitId}:settled</c>.</summary>
    public const string DebitSettled = "fee.debit-settled";

    /// <summary>The bank returned the debit, before or after it settled. Key <c>fee:debit:{debitId}:returned</c>.</summary>
    public const string DebitReturned = "fee.debit-returned";

    /// <summary>Unused prepaid balance paid back when the account closed (§4.4). Key <c>fee:closure:{id}:refunded</c>.</summary>
    public const string PoolRefunded = "fee.pool-refunded";

    public static string OrderKey(Guid orderId, string what) => $"fee:order:{orderId}:{what}";

    /// <summary>Every fee-account row type. Nothing else can touch a fee account (P2).</summary>
    public static readonly IReadOnlyList<string> All =
        [Accrued, Reserved, ReservationReleased, CreditedBack, ListingCredited, PoolToppedUp, DebitInitiated, DebitSettled, DebitReturned, PoolRefunded];

    /// <summary>The ledger's check: fee-account rows have a known type, a USD amount and an idempotency key.</summary>
    public static string CheckConstraintSql =>
        $"subject_type <> '{Subject}' OR (entry_type IN ({string.Join(", ", All.Select(t => $"'{t}'"))}) AND fiat_currency = 'USD' AND idempotency_key IS NOT NULL)";
}

/// <summary>
/// A developer's fee account at a point in the ledger, in USD minor units (project.md §4.4, D13).
/// It is never stored: <see cref="From"/> derives it from the rows every time.
/// </summary>
public sealed record FeeAccount
{
    /// <summary>Fees charged on sales, less fees credited back on refunds.</summary>
    public long ChargedMinor { get; private init; }

    /// <summary>Money received for fees: listing fees, top-ups and settled debits, less returns and closure refunds.</summary>
    public long PaidMinor { get; private init; }

    /// <summary>Fees held by checkouts that haven't settled or closed yet.</summary>
    public long HeldMinor { get; private init; }

    /// <summary>Debits started but not yet settled or returned.</summary>
    public long InFlightMinor { get; private init; }

    /// <summary>Positive: prepaid credit (the pool). Negative: fees owed.</summary>
    public long BalanceMinor => PaidMinor - ChargedMinor;

    public Money Balance => new(BalanceMinor, Currency.Usd);

    /// <summary>The prepaid pool: what is left of listing fees and top-ups after fees.</summary>
    public long PrepaidMinor => Math.Max(0, BalanceMinor);

    /// <summary>Fees owed and not covered by prepaid credit.</summary>
    public long OwedMinor => Math.Max(0, -BalanceMinor);

    /// <summary>Owed fees that no debit in flight already covers: what the next debit may collect.</summary>
    public long CollectableMinor => Math.Max(0, OwedMinor - InFlightMinor);

    /// <summary>What a developer without a mandate can still sell against (#112): balance plus grace, less holds.</summary>
    public long AvailableMinor(long graceMinor) => BalanceMinor + graceMinor - HeldMinor;

    public static FeeAccount Empty { get; } = new();

    /// <summary>
    /// Replays fee-account rows, in ledger order. Rows of other subjects are ignored. A hold
    /// ends when its order accrues or releases; a debit leaves flight when it settles or returns,
    /// and a return after settlement takes the payment back.
    /// </summary>
    /// <exception cref="InvalidOperationException">A row that can't be part of a fee account.</exception>
    public static FeeAccount From(IEnumerable<LedgerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var replay = new Replay();
        foreach (var entry in entries)
        {
            replay.Apply(entry);
        }

        return replay.Current;
    }

    /// <summary>
    /// The replay behind <see cref="From"/>, one row at a time, so a statement can show what each
    /// row did to the balance without replaying from the start for every row.
    /// </summary>
    public sealed class Replay
    {
        private readonly Dictionary<string, long> _holds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _closedHolds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _inFlight = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _settled = new(StringComparer.Ordinal);
        private long _charged;
        private long _paid;

        public FeeAccount Current => new()
        {
            ChargedMinor = _charged,
            PaidMinor = _paid,
            HeldMinor = _holds.Values.Sum(),
            InFlightMinor = _inFlight.Values.Sum(),
        };

        public long BalanceMinor => _paid - _charged;

        /// <summary>Applies one row; rows of other subjects are ignored.</summary>
        public void Apply(LedgerEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (entry.SubjectType != FeeEntries.Subject)
            {
                return;
            }

            var amount = Amount(entry);
            var about = About(entry);
            switch (entry.EntryType)
            {
                case FeeEntries.Accrued:
                    _charged = checked(_charged + amount);
                    _holds.Remove(about);
                    _closedHolds.Add(about);
                    break;
                case FeeEntries.CreditedBack:
                    _charged = checked(_charged - amount);
                    break;
                case FeeEntries.Reserved:
                    if (!_closedHolds.Contains(about))
                    {
                        _holds[about] = amount;
                    }

                    break;
                case FeeEntries.ReservationReleased:
                    _holds.Remove(about);
                    _closedHolds.Add(about);
                    break;
                case FeeEntries.ListingCredited or FeeEntries.PoolToppedUp:
                    _paid = checked(_paid + amount);
                    break;
                case FeeEntries.PoolRefunded:
                    _paid = checked(_paid - amount);
                    break;
                case FeeEntries.DebitInitiated:
                    _inFlight[about] = amount;
                    break;
                case FeeEntries.DebitSettled:
                    if (_inFlight.Remove(about))
                    {
                        _paid = checked(_paid + amount);
                        _settled[about] = amount;
                    }

                    break;
                case FeeEntries.DebitReturned:
                    _inFlight.Remove(about);
                    if (_settled.Remove(about, out var taken))
                    {
                        _paid = checked(_paid - taken);
                    }

                    break;
                default:
                    throw new InvalidOperationException($"'{entry.EntryType}' isn't a fee-account entry.");
            }
        }
    }

    /// <summary>The fee for a sale of <paramref name="usd"/>: <paramref name="feeBps"/> basis points, rounded down to the cent.</summary>
    public static Money FeeFor(Money usd, int feeBps)
    {
        ArgumentNullException.ThrowIfNull(usd);
        if (usd.Currency != Currency.Usd || usd.MinorUnits < 0)
        {
            throw new ArgumentException("Fees are charged on a non-negative USD amount.", nameof(usd));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(feeBps);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(feeBps, 10_000);
        return new Money(checked(usd.MinorUnits * feeBps) / 10_000, Currency.Usd);
    }

    private static long Amount(LedgerEntry entry) =>
        entry.FiatAmount is { } money && money.Currency == Currency.Usd && money.MinorUnits >= 0
            ? money.MinorUnits
            : throw new InvalidOperationException($"Fee-account row {entry.Id.ToString(CultureInfo.InvariantCulture)} has no USD amount.");

    // "fee:order:{id}:accrued" → "order:{id}": what the row is about, shared by a hold and its end.
    private static string About(LedgerEntry entry)
    {
        var key = entry.IdempotencyKey ?? throw new InvalidOperationException($"Fee-account row {entry.Id.ToString(CultureInfo.InvariantCulture)} has no idempotency key.");
        var parts = key.Split(':');
        return parts.Length == 4 && parts[0] == "fee" ? parts[1] + ":" + parts[2] : key;
    }
}
