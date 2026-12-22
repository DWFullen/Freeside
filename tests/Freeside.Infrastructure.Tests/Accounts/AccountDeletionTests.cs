using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Tests.Accounts;

/// <summary>Account deletion and the database part of the retention schedule (#127, privacy.md §3 and §4).</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class AccountDeletionTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly List<Guid> _refunds = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();

    // The refund rows here have no order or developer behind them (inserted with foreign keys off),
    // so they go before other tests' refund passes can see them.
    public async ValueTask DisposeAsync()
    {
        foreach (var id in _refunds)
        {
            await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"DELETE FROM refund_requests WHERE id = '{id}'");
        }
    }

    private AccountDeletion Deletion(FreesideDbContext db) =>
        new(db, new EfUnitOfWork(db), new EfLedgerWriter(db), _protection, _clock);

    private async Task<FreesideUser> UserAsync(bool developer = false)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var email = $"buyer-{Guid.NewGuid():N}@example.test";
        var user = new FreesideUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            AgeAttestedAt = _clock.GetUtcNow(),
            CreatedAt = _clock.GetUtcNow(),
        };
        db.Users.Add(user);
        if (developer)
        {
            db.Developers.Add(new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", _clock.GetUtcNow()));
        }

        await db.SaveChangesAsync(Ct);
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"""
            INSERT INTO user_passkeys (credential_id, user_id, data) VALUES (decode(md5(random()::text), 'hex'), '{user.Id}', '{"{"}{"}"}'::jsonb);
            INSERT INTO login_links (token_hash, email, normalized_email, created_at, expires_at, account_id)
            VALUES (sha256(random()::text::bytea), '{email}', '{email.ToUpperInvariant()}', now(), now() + interval '15 minutes', NULL);
            """);
        return user;
    }

    private async Task<Guid> RefundAsync(Guid accountId, string status, int ageDays)
    {
        var id = Guid.NewGuid();
        _refunds.Add(id);
        var sent = status is "Sent" or "Completed" ? $"'{Guid.NewGuid():N}', 'OnchainTransaction', now()" : "NULL, NULL, NULL";
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"""
            SET session_replication_role = replica;
            INSERT INTO refund_requests (id, order_id, entitlement_id, developer_id, title_id, holder_kind, holder_id, amount_msat, usd_minor, fee_minor,
                eligibility, destination_kind, destination, buyer_note, status, requested_at, due_at, updated_at, proof, proof_kind, sent_at)
            VALUES ('{id}', gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'Account', '{accountId:D}', 1000, 100, 12,
                'Floor', 'LightningAddress', 'buyer@wallet.example', 'a note', '{status}', now() - interval '{ageDays} days',
                now() - interval '{ageDays} days', now() - interval '{ageDays} days', {sent});
            SET session_replication_role = DEFAULT;
            """);
        return id;
    }

    private Task<long> CountAsync(string sql) => PostgresFixture.ScalarAsync<long>(postgres.SuperuserConnectionString, $"SELECT count(*) FROM {sql}");

    [Fact]
    public async Task Deleting_removes_every_way_in_and_the_personal_data_and_adds_one_ledger_row()
    {
        var user = await UserAsync();
        var refund = await RefundAsync(user.Id, "Completed", 1);
        var ledgerBefore = await CountAsync("ledger_entries");

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            Assert.Equal(DeletionBlocker.None, await Deletion(db).DeleteAsync(user.Id, "passkey", Ct));
        }

        await using var check = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var deleted = await check.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id, Ct);
        Assert.Null(deleted.Email);
        Assert.Null(deleted.NormalizedEmail);
        Assert.Null(deleted.AgeAttestedAt);
        Assert.Equal($"deleted-{user.Id:N}", deleted.UserName);
        Assert.NotEqual(user.SecurityStamp, deleted.SecurityStamp);
        Assert.Equal(DateTimeOffset.MaxValue, deleted.LockoutEnd);
        Assert.Equal(0, await CountAsync($"user_passkeys WHERE user_id = '{user.Id}'"));
        Assert.Equal(0, await CountAsync($"login_links WHERE normalized_email = '{user.NormalizedEmail}'"));
        Assert.Equal(1, await CountAsync($"refund_requests WHERE id = '{refund}' AND destination = '' AND buyer_note IS NULL"));

        // The ledger only grew: one account.deleted row, and nothing in it names the buyer.
        Assert.Equal(ledgerBefore + 1, await CountAsync("ledger_entries"));
        Assert.Equal(1, await CountAsync($"ledger_entries WHERE entry_type = 'account.deleted' AND subject_id = '{user.Id:D}'"));
        Assert.Equal(0, await CountAsync($"ledger_entries WHERE reason ILIKE '%{user.Email}%' OR actor ILIKE '%{user.Email}%'"));
    }

    [Fact]
    public async Task Developers_and_accounts_with_a_refund_in_progress_are_refused_and_nothing_changes()
    {
        var developer = await UserAsync(developer: true);
        var buyer = await UserAsync();
        await RefundAsync(buyer.Id, "Approved", 1);

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        Assert.Equal(DeletionBlocker.Developer, await Deletion(db).DeleteAsync(developer.Id, "passkey", Ct));
        Assert.Equal(DeletionBlocker.OpenRefund, await Deletion(db).DeleteAsync(buyer.Id, "passkey", Ct));

        Assert.Equal(2, await CountAsync($"users WHERE id IN ('{developer.Id}', '{buyer.Id}') AND email IS NOT NULL"));
        Assert.Equal(0, await CountAsync($"ledger_entries WHERE entry_type = 'account.deleted' AND subject_id IN ('{developer.Id:D}', '{buyer.Id:D}')"));
    }

    [Fact]
    public async Task An_emailed_token_works_only_for_its_account_and_only_until_the_account_changes()
    {
        var user = await UserAsync();
        var other = await UserAsync();
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var deletion = Deletion(db);
        var token = deletion.CreateToken(user);

        Assert.True(deletion.TokenIsFor(token, user));
        Assert.False(deletion.TokenIsFor(token, other));
        Assert.False(deletion.TokenIsFor("not-a-token", user));
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        Assert.False(deletion.TokenIsFor(token, user));
    }

    [Fact]
    public async Task Retention_clears_old_links_and_old_refund_destinations_only()
    {
        var user = await UserAsync();
        var oldRefund = await RefundAsync(user.Id, "Completed", 181);
        var recentRefund = await RefundAsync(user.Id, "Declined", 30);
        var openRefund = await RefundAsync(user.Id, "Requested", 400);
        await PostgresFixture.ExecuteAsync(postgres.SuperuserConnectionString, $"""
            INSERT INTO login_links (token_hash, email, normalized_email, created_at, expires_at)
            VALUES (sha256(random()::text::bytea), 'old@example.test', 'OLD-{user.Id:N}', now() - interval '3 days', now() - interval '2 days');
            """);

        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            Assert.True(await new PrivacyRetention(db, _clock).RunAsync(Ct) >= 2);
        }

        Assert.Equal(0, await CountAsync($"login_links WHERE normalized_email = 'OLD-{user.Id:N}'"));
        Assert.Equal(1, await CountAsync($"login_links WHERE normalized_email = '{user.NormalizedEmail}'"));
        Assert.Equal(1, await CountAsync($"refund_requests WHERE id = '{oldRefund}' AND destination = ''"));
        Assert.Equal(1, await CountAsync($"refund_requests WHERE id = '{recentRefund}' AND destination <> ''"));
        Assert.Equal(1, await CountAsync($"refund_requests WHERE id = '{openRefund}' AND destination <> ''"));
    }
}
