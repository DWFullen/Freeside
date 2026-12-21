using System.Numerics;
using FsCheck;
using FsCheck.Xunit;
using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;

namespace Freeside.Core.Tests.Fees;

/// <summary>
/// The fee account (#109; project.md §4.4, D1, D2, D13): the fee rule, and balances replayed
/// from ledger rows, never stored (AGENTS.md §2, invariants 5 and 7).
/// </summary>
public sealed class FeeAccountTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    // The rule: fee = floor(usd × bps / 10,000) cents. Never more than the exact share, and less by under a cent.
    [Property(MaxTest = 2000)]
    public bool The_fee_is_the_exact_share_rounded_down_to_the_cent(DoNotSize<long> rawUsd, ushort rawBps)
    {
        var usd = new Money((rawUsd.Item & long.MaxValue) % 100_000_000_000, Currency.Usd);
        var bps = rawBps % 10_001;

        var fee = FeeAccount.FeeFor(usd, bps).MinorUnits;

        var exact = new BigInteger(usd.MinorUnits) * bps;
        return fee * 10_000L <= exact && exact < (fee + 1) * new BigInteger(10_000) && fee <= usd.MinorUnits;
    }

    [Theory]
    [InlineData(100, 1200, 12)]
    [InlineData(999, 1200, 119)]
    [InlineData(1, 1200, 0)]
    [InlineData(2_000, 1200, 240)]
    public void Twelve_percent_examples(long usd, int bps, long fee) =>
        Assert.Equal(fee, FeeAccount.FeeFor(new Money(usd, Currency.Usd), bps).MinorUnits);

    [Fact]
    public void A_listing_fee_is_prepaid_credit_that_sales_draw_down_until_fees_are_owed()
    {
        var rows = new Rows()
            .Add(FeeEntries.ListingCredited, 10_000, "fee:listing:t1:credited")
            .Add(FeeEntries.Accrued, 6_000, "fee:order:o1:accrued");
        Assert.Equal(4_000, FeeAccount.From(rows).PrepaidMinor);

        rows.Add(FeeEntries.Accrued, 6_000, "fee:order:o2:accrued");
        var account = FeeAccount.From(rows);

        Assert.Equal(0, account.PrepaidMinor);
        Assert.Equal(2_000, account.OwedMinor);
        Assert.Equal(-2_000, account.Balance.MinorUnits);
    }

    [Fact]
    public void A_refund_credits_the_fee_back()
    {
        var rows = new Rows()
            .Add(FeeEntries.Accrued, 240, "fee:order:o1:accrued")
            .Add(FeeEntries.CreditedBack, 240, "fee:order:o1:credited-back");

        Assert.Equal(0, FeeAccount.From(rows).BalanceMinor);
    }

    [Fact]
    public void A_hold_lasts_until_its_order_accrues_or_closes()
    {
        var rows = new Rows()
            .Add(FeeEntries.PoolToppedUp, 1_000, "fee:topup:u1:credited")
            .Add(FeeEntries.Reserved, 240, "fee:order:o1:reserved")
            .Add(FeeEntries.Reserved, 120, "fee:order:o2:reserved");
        Assert.Equal(360, FeeAccount.From(rows).HeldMinor);
        Assert.Equal(1_000 + 5_000 - 360, FeeAccount.From(rows).AvailableMinor(5_000));

        rows.Add(FeeEntries.Accrued, 240, "fee:order:o1:accrued")
            .Add(FeeEntries.ReservationReleased, 120, "fee:order:o2:reservation-released");
        var account = FeeAccount.From(rows);

        Assert.Equal(0, account.HeldMinor);
        Assert.Equal(760, account.PrepaidMinor);
    }

    [Fact]
    public void A_debit_pays_owed_fees_when_it_settles_and_a_later_return_takes_that_back()
    {
        var rows = new Rows()
            .Add(FeeEntries.Accrued, 50_000, "fee:order:o1:accrued")
            .Add(FeeEntries.DebitInitiated, 50_000, "fee:debit:d1:initiated");
        var pending = FeeAccount.From(rows);
        Assert.Equal(50_000, pending.OwedMinor);
        Assert.Equal(0, pending.CollectableMinor);

        rows.Add(FeeEntries.DebitSettled, 50_000, "fee:debit:d1:settled");
        Assert.Equal(0, FeeAccount.From(rows).OwedMinor);

        rows.Add(FeeEntries.DebitReturned, 50_000, "fee:debit:d1:returned");
        var returned = FeeAccount.From(rows);
        Assert.Equal(50_000, returned.OwedMinor);
        Assert.Equal(50_000, returned.CollectableMinor);
    }

    [Fact]
    public void A_debit_returned_before_it_settles_was_never_a_payment()
    {
        var rows = new Rows()
            .Add(FeeEntries.Accrued, 2_000, "fee:order:o1:accrued")
            .Add(FeeEntries.DebitInitiated, 2_000, "fee:debit:d1:initiated")
            .Add(FeeEntries.DebitReturned, 2_000, "fee:debit:d1:returned");

        var account = FeeAccount.From(rows);

        Assert.Equal(2_000, account.OwedMinor);
        Assert.Equal(0, account.InFlightMinor);
    }

    [Fact]
    public void Rows_of_other_subjects_are_ignored_and_unknown_fee_rows_are_refused()
    {
        var rows = new Rows().Add(FeeEntries.Accrued, 100, "fee:order:o1:accrued");
        rows.Add("order.created", 5_000, "order:o1:created", subject: "order");
        Assert.Equal(-100, FeeAccount.From(rows).BalanceMinor);

        rows.Add("fee.transferred", 100, "fee:x:y:z");
        Assert.Throws<InvalidOperationException>(() => FeeAccount.From(rows));
    }

    // The balance is the same whether it is replayed at once or row by row: no hidden state.
    [Property(MaxTest = 300)]
    public bool The_balance_is_credits_minus_charges_for_any_sequence(NonEmptyArray<PositiveInt> amounts, NonEmptyArray<bool> credits)
    {
        var rows = new Rows();
        long expected = 0;
        for (var i = 0; i < amounts.Get.Length; i++)
        {
            var amount = amounts.Get[i].Get;
            if (credits.Get[i % credits.Get.Length])
            {
                rows.Add(FeeEntries.PoolToppedUp, amount, $"fee:topup:{i}:credited");
                expected += amount;
            }
            else
            {
                rows.Add(FeeEntries.Accrued, amount, $"fee:order:{i}:accrued");
                expected -= amount;
            }
        }

        return FeeAccount.From(rows).BalanceMinor == expected;
    }

    private sealed class Rows : List<LedgerEntry>
    {
        public Rows Add(string type, long usd, string key, string subject = FeeEntries.Subject)
        {
            Add(new LedgerEntry
            {
                OccurredAt = _now,
                EntryType = type,
                SubjectType = subject,
                SubjectId = "dev",
                FiatAmount = new Money(usd, Currency.Usd),
                Source = "test",
                Actor = "system",
                CorrelationId = "corr",
                IdempotencyKey = key,
            });
            return this;
        }
    }
}
