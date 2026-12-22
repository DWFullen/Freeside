using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Freeside.Core.Email;
using Freeside.Core.Messaging;
using Freeside.Core.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Accounts;

/// <summary>What happened to an account that its owner should hear about.</summary>
public enum AccountEvent
{
    /// <summary>A passkey sign-in (project.md §3.3: other authenticators hear of new logins).</summary>
    SignedInWithPasskey = 1,

    PasskeyAdded = 2,

    PasskeyRemoved = 3,

    /// <summary>Sent to the address that was removed or replaced.</summary>
    EmailRemoved = 4,

    EmailAdded = 5,

    /// <summary>Carries the deletion link for an account without a passkey (#127).</summary>
    DeletionRequested = 6,

    /// <summary>Sent to the old address as the account is deleted.</summary>
    AccountDeleted = 7,
}

/// <summary>
/// Security notices to the account's email (#82). They say what happened and when, nothing more:
/// no IP address or device, which the platform doesn't keep (invariant 10). The outbox row holds
/// the address only encrypted with Data Protection, as login links do.
/// </summary>
public sealed class AccountNotices(IOutbox outbox, IUnitOfWork unitOfWork, IDataProtectionProvider dataProtection, Microsoft.Extensions.Options.IOptions<AuthOptions> options, TimeProvider time)
{
    public const string MessageType = "email.account-notice";

    internal const string Purpose = "Freeside.Accounts.AccountNotice.v1";

    // A notice not delivered within a week is stale; the worker drops it.
    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>Queues a notice to <paramref name="to"/>; does nothing when the account has no email.</summary>
    public async Task NotifyAsync(string? to, AccountEvent kind, CancellationToken cancellationToken = default) =>
        await NotifyAsync(to, kind, link: null, cancellationToken).ConfigureAwait(false);

    /// <summary>As above, with <paramref name="link"/> in place of the account page (the deletion link).</summary>
    public async Task NotifyAsync(string? to, AccountEvent kind, Uri? link, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(to))
        {
            return;
        }

        var content = new Notice(to, kind, time.GetUtcNow(), (link ?? new Uri(options.Value.GetPublicOrigin(), "/account")).AbsoluteUri);
        var sealedContent = dataProtection.CreateProtector(Purpose).ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(content), Lifetime);
        await unitOfWork.ExecuteAsync(
            _ =>
            {
                outbox.Add(MessageType, JsonSerializer.Serialize(new Envelope(sealedContent)));
                return Task.CompletedTask;
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static Notice? Unprotect(IDataProtectionProvider provider, string payload)
    {
        if (JsonSerializer.Deserialize<Envelope>(payload)?.Sealed is not { Length: > 0 } sealedContent)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Notice>(provider.CreateProtector(Purpose).ToTimeLimitedDataProtector().Unprotect(sealedContent, out _));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    internal static EmailMessage ToMessage(Notice notice)
    {
        var when = notice.At.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        if (notice.Kind == AccountEvent.DeletionRequested)
        {
            return new EmailMessage(notice.To, "Confirm deleting your Freeside account", $"""
                Someone asked to delete your Freeside account at {when}. To go ahead, open this link while signed in, within 30 minutes:

                {notice.AccountPage}

                Deleting removes this address and every way to sign in. If you didn't ask for this, ignore this email; nothing changes.
                """);
        }

        if (notice.Kind == AccountEvent.AccountDeleted)
        {
            return new EmailMessage(notice.To, "Your Freeside account was deleted", $"""
                Your Freeside account was deleted at {when}. This address, your passkeys and your sign-in links are gone, and this is the last email we'll send here.

                The library export and signed receipts you saved still prove your purchases.
                """);
        }

        var (subject, what) = notice.Kind switch
        {
            AccountEvent.SignedInWithPasskey => ("New sign-in to your Freeside account", $"Your Freeside account was signed in to with a passkey at {when}."),
            AccountEvent.PasskeyAdded => ("A passkey was added to your Freeside account", $"A new passkey was added to your Freeside account at {when}."),
            AccountEvent.PasskeyRemoved => ("A passkey was removed from your Freeside account", $"A passkey was removed from your Freeside account at {when}."),
            AccountEvent.EmailRemoved => ("This address was removed from a Freeside account", $"This address was removed from your Freeside account at {when}. You'll get no more sign-in links or receipts here."),
            _ => ("This address was added to your Freeside account", $"This address was added to your Freeside account at {when}. You can now sign in with an email link."),
        };
        return new EmailMessage(notice.To, subject, $"""
            {what}

            If that was you, there's nothing to do. If it wasn't, sign in at {notice.AccountPage}, remove any passkey you don't recognize, and add a new one.
            """);
    }

    internal sealed record Notice(string To, AccountEvent Kind, DateTimeOffset At, string AccountPage);

    private sealed record Envelope(string Sealed);
}

/// <summary>Sends queued account notices (the worker).</summary>
internal sealed partial class AccountNoticeEmailHandler(
    IDataProtectionProvider dataProtection,
    IEmailSender sender,
    ILogger<AccountNoticeEmailHandler> logger) : IOutboxHandler
{
    public string MessageType => AccountNotices.MessageType;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (AccountNotices.Unprotect(dataProtection, message.Payload) is not { } notice)
        {
            LogNotSent(logger, message.Id);
            return;
        }

        await sender.SendAsync(AccountNotices.ToMessage(notice), cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account notice {OutboxId} not sent: it expired before delivery, or the payload can't be read.")]
    private static partial void LogNotSent(ILogger logger, long outboxId);
}
