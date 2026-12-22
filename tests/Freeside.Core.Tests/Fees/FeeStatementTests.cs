using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;

namespace Freeside.Core.Tests.Fees;

/// <summary>Monthly fee statements (#115) reconcile to the ledger replay.</summary>
public sealed class FeeStatementTests
{
    private static readonly DateOnly _december = new(2026, 12, 1);

    [Fact]
    public void A_statement_carries_the_previous_balance_and_shows_what_each_row_did()
    {
        List<LedgerEntry> rows =
        [
            Row(FeeEntries.ListingCredited, 10_000, "fee:listing:t1:credited", new(2026, 11, 20)),
            Row(FeeEntries.Accrued, 1_200, "fee:order:o1:accrued", new(2026, 11, 25)),
            Row(FeeEntries.Reserved, 600, "fee:order:o2:reserved", new(2026, 12, 2)),
            Row(FeeEntries.Accrued, 600, "fee:order:o2:accrued", new(2026, 12, 2)),
            Row(FeeEntries.CreditedBack, 600, "fee:order:o2:credited-back", new(2026, 12, 9)),
            Row(FeeEntries.Accrued, 9_400, "fee:order:o3:accrued", new(2026, 12, 10)),
            Row(FeeEntries.DebitInitiated, 1_200, "fee:debit:d1:initiated", new(2026, 12, 15)),
            Row(FeeEntries.DebitSettled, 1_200, "fee:debit:d1:settled", new(2026, 12, 18)),
            Row(FeeEntries.DebitReturned, 1_200, "fee:debit:d1:returned", new(2026, 12, 20)),
            Row(FeeEntries.Accrued, 50_000, "fee:order:o4:accrued", new(2027, 1, 2)),
        ];

        var statement = FeeStatement.For(rows, _december);

        Assert.Equal(8_800, statement.OpeningBalanceMinor);
        Assert.Equal(7, statement.Lines.Count);
        Assert.Equal([0, -600, 600, -9_400, 0, 1_200, -1_200], statement.Lines.Select(l => l.BalanceEffectMinor));
        Assert.Equal(-600, statement.ClosingBalanceMinor);
        Assert.Equal(FeeAccount.From(rows.Take(9)).BalanceMinor, statement.ClosingBalanceMinor);
        Assert.Equal((10_000, 600, 1_200, 1_200), (statement.ChargedMinor, statement.CreditedBackMinor, statement.DebitsSettledMinor, statement.DebitsReturnedMinor));
        Assert.True(statement.Reconciles);
    }

    [Fact]
    public void A_quiet_month_shows_the_balance_unchanged()
    {
        List<LedgerEntry> rows = [Row(FeeEntries.PoolToppedUp, 5_000, "fee:topup:p1:credited", new(2026, 10, 1))];

        var statement = FeeStatement.For(rows, _december);

        Assert.Empty(statement.Lines);
        Assert.Equal((5_000, 5_000), (statement.OpeningBalanceMinor, statement.ClosingBalanceMinor));
    }

    private static LedgerEntry Row(string type, long usd, string key, DateOnly day) => new()
    {
        OccurredAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
        EntryType = type,
        SubjectType = FeeEntries.Subject,
        SubjectId = "dev",
        FiatAmount = new Money(usd, Currency.Usd),
        Source = "test",
        Actor = "system",
        CorrelationId = "corr",
        IdempotencyKey = key,
    };
}
