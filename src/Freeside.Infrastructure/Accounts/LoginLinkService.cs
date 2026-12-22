using System.Buffers.Text;
using System.Security.Cryptography;
using Freeside.Core.Messaging;
using Freeside.Core.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Accounts;

/// <summary>
/// Email login links (docs/plans/phase-0.md, PR 7). A link is single use, stored as a hash, and
/// works for <see cref="AuthOptions.LoginLinkLifetime"/>. Requesting one does the same work and gives
/// the same result whether or not an account exists: a link for an unknown address creates the
/// account when it is used (project.md §3.3).
/// </summary>
public sealed class LoginLinkService(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    IOutbox outbox,
    ILookupNormalizer normalizer,
    IDataProtectionProvider dataProtection,
    IOptions<AuthOptions> options,
    TimeProvider time)
{
    /// <summary>The page that shows the confirm button. A GET never uses the link up.</summary>
    public const string ConfirmPath = "/account/login/confirm";

    private const int _tokenBytes = 32;

    // Consumed and expired rows are kept this long after expiry (for the per-address limit), then purged.
    private static readonly TimeSpan _retention = TimeSpan.FromDays(1);

    /// <summary>True for a single address that fits the column.</summary>
    public static bool IsValidEmail(string? email) =>
        email is { Length: > 0 and <= LoginLinkRecord.MaxEmailLength }
        && email.Trim().Length == email.Length
        && System.Net.Mail.MailAddress.TryCreate(email, out var parsed)
        && string.Equals(parsed.Address, email, StringComparison.Ordinal);

    /// <summary>
    /// Records a link and queues its email in one transaction. Over the per-address limit it does
    /// nothing, and says nothing: the caller shows the same page either way.
    /// </summary>
    public Task RequestAsync(string email, CancellationToken cancellationToken) => RequestAsync(email, null, cancellationToken);

    /// <summary>
    /// A link that adds <paramref name="email"/> to the signed-in account <paramref name="accountId"/>
    /// (#82). Same limits and the same silence as a sign-in link.
    /// </summary>
    public Task RequestAddEmailAsync(Guid accountId, string email, CancellationToken cancellationToken) =>
        RequestAsync(email, accountId, cancellationToken);

    /// <summary>The account an unused, unexpired link would add its address to; null for a sign-in link or an unusable one.</summary>
    public async Task<Guid?> AccountOfAsync(string? token, CancellationToken cancellationToken)
    {
        if (Hash(token) is not { } hash)
        {
            return null;
        }

        var now = time.GetUtcNow();
        return await db.LoginLinks.AsNoTracking()
            .Where(l => l.TokenHash == hash && l.ConsumedAt == null && l.ExpiresAt > now)
            .Select(l => l.AccountId)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RequestAsync(string email, Guid? accountId, CancellationToken cancellationToken)
    {
        if (!IsValidEmail(email))
        {
            throw new ArgumentException("Not a valid email address.", nameof(email));
        }

        var settings = options.Value;
        var now = time.GetUtcNow();
        var normalized = normalizer.NormalizeEmail(email);

        var purgeBefore = now - _retention;
        await db.LoginLinks.Where(l => l.ExpiresAt < purgeBefore).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        var windowStart = now - settings.LoginLinks.PerEmailWindow;
        var recent = await db.LoginLinks
            .CountAsync(l => l.NormalizedEmail == normalized && l.CreatedAt > windowStart, cancellationToken)
            .ConfigureAwait(false);
        if (recent >= settings.LoginLinks.PerEmailLimit)
        {
            return;
        }

        var token = RandomNumberGenerator.GetBytes(_tokenBytes);
        var link = new Uri(settings.GetPublicOrigin(), $"{ConfirmPath}?token={Base64Url.EncodeToString(token)}");
        var payload = LoginLinkEmail.Protect(dataProtection, new LoginLinkEmail.Content(email, link.AbsoluteUri, accountId is not null));

        await unitOfWork.ExecuteAsync(_ =>
        {
            db.LoginLinks.Add(new LoginLinkRecord
            {
                TokenHash = SHA256.HashData(token),
                Email = email,
                NormalizedEmail = normalized,
                CreatedAt = now,
                ExpiresAt = now + AuthOptions.LoginLinkLifetime,
                AccountId = accountId,
            });
            outbox.Add(LoginLinkEmail.MessageType, payload);
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Uses a link up and returns its address, or null if the token is unknown, expired or already
    /// used. Two concurrent uses can't both succeed: the conditional update lets only one through.
    /// </summary>
    public async Task<ConsumedLink?> ConsumeAsync(string? token, CancellationToken cancellationToken)
    {
        if (Hash(token) is not { } hash)
        {
            return null;
        }

        var now = time.GetUtcNow();
        var link = await db.LoginLinks.AsNoTracking()
            .Where(l => l.TokenHash == hash && l.ConsumedAt == null && l.ExpiresAt > now)
            .Select(l => new { l.Id, l.Email, l.AccountId })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (link is null)
        {
            return null;
        }

        var used = await db.LoginLinks
            .Where(l => l.Id == link.Id && l.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ConsumedAt, now), cancellationToken).ConfigureAwait(false);
        return used == 1 ? new ConsumedLink(link.Email, link.AccountId) : null;
    }

    private static byte[]? Hash(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 64)
        {
            return null;
        }

        var bytes = new byte[Base64Url.GetMaxDecodedLength(token.Length)];
        return Base64Url.DecodeFromChars(token, bytes, out _, out var written) == System.Buffers.OperationStatus.Done && written == _tokenBytes
            ? SHA256.HashData(bytes.AsSpan(0, written))
            : null;
    }
}

/// <summary>A used link: its address, and the account it adds the address to, if any (#82).</summary>
public sealed record ConsumedLink(string Email, Guid? AccountId);
