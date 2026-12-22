using System.Security.Cryptography;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Accounts;

public enum DeletionBlocker
{
    None = 0,

    /// <summary>Developer accounts close through support, so buyers keep their builds (P3).</summary>
    Developer = 1,

    /// <summary>A refund is still in progress and needs its destination.</summary>
    OpenRefund = 2,
}

/// <summary>
/// Deleting a buyer account at its owner's request (#127; docs/instructions/privacy.md). The
/// account row stays, with nothing personal left in it, because orders, entitlements and the
/// append-only ledger refer to its opaque ID. What goes: the email address, every way to sign in,
/// login links, the age attestation, and the account's refund destinations and notes. Nothing is
/// rewritten in the ledger; the deletion adds one row. Signed receipts the buyer exported still
/// prove their purchases, because they carry no personal data.
/// </summary>
public sealed class AccountDeletion(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, IDataProtectionProvider dataProtection, TimeProvider time)
{
    public const string EntryType = "account.deleted";

    /// <summary>How long an emailed deletion link works.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(30);

    private const string _purpose = "Freeside.Accounts.Delete.v1";

    public async Task<DeletionBlocker> CheckAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (await db.Developers.AnyAsync(d => d.AccountId == accountId, cancellationToken).ConfigureAwait(false))
        {
            return DeletionBlocker.Developer;
        }

        var holder = accountId.ToString("D");
        var open = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM refund_requests
            WHERE holder_kind = 'Account' AND holder_id = {holder} AND status IN ('Requested', 'Approved', 'Sent')
            LIMIT 1
            """).AnyAsync(cancellationToken).ConfigureAwait(false);
        return open ? DeletionBlocker.OpenRefund : DeletionBlocker.None;
    }

    /// <summary>A link token for an account without a passkey. It stops working once the account changes (security stamp).</summary>
    public string CreateToken(FreesideUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Protector().Protect($"{user.Id:D}|{user.SecurityStamp}", LinkLifetime);
    }

    /// <summary>The account a token is for, if it is still valid for <paramref name="user"/>.</summary>
    public bool TokenIsFor(string? token, FreesideUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        try
        {
            var text = Protector().Unprotect(token, out _);
            return string.Equals(text, $"{user.Id:D}|{user.SecurityStamp}", StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Deletes the account's personal data. Returns what stopped it, or <see cref="DeletionBlocker.None"/>.</summary>
    public async Task<DeletionBlocker> DeleteAsync(Guid accountId, string confirmedBy, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmedBy);
        var blocker = DeletionBlocker.None;
        await unitOfWork.ExecuteAsync(async ct =>
        {
            // Lock the account so a sign-in or a second request can't interleave.
            var user = await db.Users.FromSql($"SELECT * FROM users WHERE id = {accountId} FOR UPDATE").AsTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (user is null)
            {
                throw new InvalidOperationException("No such account.");
            }

            blocker = await CheckAsync(accountId, ct).ConfigureAwait(false);
            if (blocker != DeletionBlocker.None)
            {
                return;
            }

            var holder = accountId.ToString("D");
            var oldEmail = user.NormalizedEmail;
            var anonymous = $"deleted-{accountId:N}";
            user.Email = null;
            user.NormalizedEmail = null;
            user.EmailConfirmed = false;
            user.UserName = anonymous;
            user.NormalizedUserName = anonymous.ToUpperInvariant();
            user.PasswordHash = null;
            user.PhoneNumber = null;
            user.PhoneNumberConfirmed = false;
            user.TwoFactorEnabled = false;
            user.AgeAttestedAt = null;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            user.LockoutEnabled = true;
            user.LockoutEnd = DateTimeOffset.MaxValue;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            await db.Database.ExecuteSqlAsync($"DELETE FROM user_passkeys WHERE user_id = {accountId}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"DELETE FROM user_logins WHERE user_id = {accountId}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"DELETE FROM user_tokens WHERE user_id = {accountId}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"DELETE FROM user_claims WHERE user_id = {accountId}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"DELETE FROM login_links WHERE account_id = {accountId} OR ({oldEmail} IS NOT NULL AND normalized_email = {oldEmail})", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE refund_requests SET destination = '', buyer_note = NULL WHERE holder_kind = 'Account' AND holder_id = {holder}", ct).ConfigureAwait(false);

            await ledger.AppendAsync(
                new LedgerEntry
                {
                    OccurredAt = time.GetUtcNow(),
                    EntryType = EntryType,
                    SubjectType = "account",
                    SubjectId = holder,
                    PreviousState = "active",
                    NextState = "deleted",
                    Source = "account",
                    Actor = $"account:{holder}",
                    Reason = $"Deleted at the owner's request, confirmed by {confirmedBy}.",
                    CorrelationId = $"account-deletion:{holder}",
                    IdempotencyKey = $"account-deleted:{holder}",
                },
                ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return blocker;
    }

    private ITimeLimitedDataProtector Protector() => dataProtection.CreateProtector(_purpose).ToTimeLimitedDataProtector();
}

/// <summary>
/// The parts of the retention schedule the database can enforce (#127; privacy.md §3), daily:
/// used or expired login links after a day, and refund destinations and notes 180 days after the
/// refund ended. Queue bodies are cleared by <c>queue_cleanup()</c> (#135).
/// </summary>
public sealed class PrivacyRetention(FreesideDbContext db, TimeProvider time)
{
    public static readonly TimeSpan LoginLinks = TimeSpan.FromDays(1);
    public static readonly TimeSpan RefundDestinations = TimeSpan.FromDays(180);

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var links = now - LoginLinks;
        var refunds = now - RefundDestinations;
        var changed = await db.Database.ExecuteSqlAsync(
            $"DELETE FROM login_links WHERE expires_at < {links} OR consumed_at < {links}", cancellationToken).ConfigureAwait(false);
        changed += await db.Database.ExecuteSqlAsync($"""
            UPDATE refund_requests SET destination = '', buyer_note = NULL
            WHERE status IN ('Completed', 'Declined') AND updated_at < {refunds} AND (destination <> '' OR buyer_note IS NOT NULL)
            """, cancellationToken).ConfigureAwait(false);
        return changed;
    }
}

internal sealed partial class PrivacyRetentionService(IServiceScopeFactory scopes, TimeProvider time, ILogger<PrivacyRetentionService> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var changed = await scope.ServiceProvider.GetRequiredService<PrivacyRetention>().RunAsync(stoppingToken).ConfigureAwait(false);
                LogRan(logger, changed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(Every, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Privacy retention cleared {Rows} rows.")]
    private static partial void LogRan(ILogger logger, int rows);

    [LoggerMessage(Level = LogLevel.Error, Message = "Privacy retention failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
