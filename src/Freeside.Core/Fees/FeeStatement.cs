using Freeside.Core.Ledger;

namespace Freeside.Core.Fees;

/// <summary>One fee-account row on a statement, and what it did to the balance (0 for holds and debits in flight).</summary>
public sealed record FeeStatementLine(DateTimeOffset At, string EntryType, long AmountMinor, long BalanceEffectMinor, string Reference);

/// <summary>
/// A monthly fee statement (#115; project.md §3.1, §4.4), derived from the ledger like every
/// balance (invariant 7): the balance at the start of the month, every fee-account row in it, and
/// the balance at the end. <see cref="Reconciles"/> holds by construction and is checked anyway.
/// </summary>
public sealed record FeeStatement(
    DateOnly Month,
    long OpeningBalanceMinor,
    IReadOnlyList<FeeStatementLine> Lines,
    long ClosingBalanceMinor,
    long ChargedMinor,
    long CreditedBackMinor,
    long PrepaidCreditsMinor,
    long DebitsSettledMinor,
    long DebitsReturnedMinor)
{
    public bool Reconciles => OpeningBalanceMinor + Lines.Sum(l => l.BalanceEffectMinor) == ClosingBalanceMinor;

    /// <summary>The statement for the UTC calendar month starting at <paramref name="month"/> (its day is ignored).</summary>
    public static FeeStatement For(IEnumerable<LedgerEntry> entries, DateOnly month)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var first = new DateOnly(month.Year, month.Month, 1);
        var start = new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddMonths(1);

        var replay = new FeeAccount.Replay();
        long opening = 0;
        var openingTaken = false;
        var lines = new List<FeeStatementLine>();
        long charged = 0, creditedBack = 0, prepaid = 0, settled = 0, returned = 0;
        foreach (var entry in entries.Where(e => e.SubjectType == FeeEntries.Subject).OrderBy(e => e.Id))
        {
            // Ledger order (ID) is what the balance follows; a row dated after the month is left out.
            if (entry.OccurredAt >= end)
            {
                continue;
            }

            if (entry.OccurredAt >= start && !openingTaken)
            {
                opening = replay.BalanceMinor;
                openingTaken = true;
            }

            var before = replay.BalanceMinor;
            replay.Apply(entry);
            if (!openingTaken)
            {
                continue;
            }

            var effect = replay.BalanceMinor - before;
            var amount = entry.FiatAmount!.MinorUnits;
            lines.Add(new FeeStatementLine(entry.OccurredAt, entry.EntryType, amount, effect, entry.IdempotencyKey ?? ""));
            switch (entry.EntryType)
            {
                case FeeEntries.Accrued:
                    charged += amount;
                    break;
                case FeeEntries.CreditedBack:
                    creditedBack += amount;
                    break;
                case FeeEntries.ListingCredited or FeeEntries.PoolToppedUp:
                    prepaid += amount;
                    break;
                case FeeEntries.DebitSettled:
                    settled += effect;
                    break;
                case FeeEntries.DebitReturned:
                    returned += -effect;
                    break;
                default:
                    break;
            }
        }

        if (!openingTaken)
        {
            opening = replay.BalanceMinor;
        }

        var statement = new FeeStatement(first, opening, lines, replay.BalanceMinor, charged, creditedBack, prepaid, settled, returned);
        return statement.Reconciles ? statement : throw new InvalidOperationException("A fee statement didn't reconcile to the ledger.");
    }
}
