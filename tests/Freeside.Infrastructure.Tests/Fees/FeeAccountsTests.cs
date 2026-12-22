using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Ledger;

namespace Freeside.Infrastructure.Tests.Fees;

/// <summary>
/// Fee accounts against the real ledger (#109): credits are idempotent rows, and the balance is
/// a replay of exactly those rows (project.md §4.4; AGENTS.md §2, invariant 7).
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class FeeAccountsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Listing_fees_top_ups_and_refund_credits_count_once_and_the_balance_is_their_replay()
    {
        var developer = Guid.NewGuid();
        var title = Guid.NewGuid();
        var order = Guid.NewGuid();

        Assert.True(await WithAccountsAsync(a => a.CreditListingFeeAsync(developer, title, "btcpay-platform", "inv-1", "corr-1", Ct)));
        Assert.False(await WithAccountsAsync(a => a.CreditListingFeeAsync(developer, title, "btcpay-platform", "inv-1", "corr-1", Ct)));
        Assert.True(await WithAccountsAsync(a => a.CreditTopUpAsync(developer, Guid.NewGuid(), new Money(2_500, Currency.Usd), "btcpay-platform", "inv-2", "corr-2", Ct)));
        await AppendAsync(developer, FeeEntries.Accrued, 15_000, FeeEntries.OrderKey(order, "accrued"));
        Assert.True(await WithAccountsAsync(a => a.CreditBackAsync(developer, order, new Money(15_000, Currency.Usd), "dev@studio", "refund approved", "corr-3", Ct)));
        Assert.False(await WithAccountsAsync(a => a.CreditBackAsync(developer, order, new Money(15_000, Currency.Usd), "dev@studio", "refund approved", "corr-3", Ct)));

        var account = await WithAccountsAsync(a => a.GetAsync(developer, Ct));

        Assert.Equal(12_500, account.PrepaidMinor);
        await using var db = PostgresFixture.CreateContext(postgres.SuperuserConnectionString);
        var replay = FeeAccount.From([.. db.LedgerEntries.Where(e => e.SubjectId == developer.ToString("D")).OrderBy(e => e.Id)]);
        Assert.Equal(replay, account);
        Assert.Equal(4L, await PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE subject_type = 'fee-account' AND subject_id = '{developer:D}'"));
    }

    [Fact]
    public async Task Credits_must_be_positive_usd()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => WithAccountsAsync(a => a.CreditTopUpAsync(Guid.NewGuid(), Guid.NewGuid(), new Money(0, Currency.Usd), "s", null, "c", Ct)));
        await Assert.ThrowsAsync<ArgumentException>(() => WithAccountsAsync(a => a.CreditTopUpAsync(Guid.NewGuid(), Guid.NewGuid(), new Money(100, Currency.FromCode("EUR")), "s", null, "c", Ct)));
    }

    [Fact]
    public async Task Another_developers_rows_do_not_leak_into_an_account()
    {
        var mine = Guid.NewGuid();
        await WithAccountsAsync(a => a.CreditListingFeeAsync(Guid.NewGuid(), Guid.NewGuid(), "s", null, "c", Ct));

        Assert.Equal(FeeAccount.Empty, await WithAccountsAsync(a => a.GetAsync(mine, Ct)));
    }

    private async Task<T> WithAccountsAsync<T>(Func<FeeAccounts, Task<T>> action)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await action(new FeeAccounts(db, new EfLedgerWriter(db), TimeProvider.System));
    }

    private async Task AppendAsync(Guid developer, string type, long usd, string key)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        await new EfLedgerWriter(db).AppendAsync(new LedgerEntry
        {
            OccurredAt = DateTimeOffset.UtcNow, EntryType = type, SubjectType = FeeEntries.Subject, SubjectId = developer.ToString("D"),
            FiatAmount = new Money(usd, Currency.Usd), Source = "test", Actor = "system", CorrelationId = "corr", IdempotencyKey = key,
        }, Ct);
    }
}
