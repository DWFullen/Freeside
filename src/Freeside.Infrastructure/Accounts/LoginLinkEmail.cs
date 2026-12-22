using System.Security.Cryptography;
using System.Text.Json;
using Freeside.Core.Email;
using Freeside.Core.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Accounts;

/// <summary>
/// The login-link email as it travels through the outbox. The address and the link are encrypted
/// with Data Protection and expire with the link, so the outbox table never holds a usable token
/// or a readable address.
/// </summary>
internal static class LoginLinkEmail
{
    public const string MessageType = "email.login-link";

    private const string _purpose = "Freeside.Accounts.LoginLinkEmail.v1";

    public static string Protect(IDataProtectionProvider provider, Content content)
    {
        var protector = provider.CreateProtector(_purpose).ToTimeLimitedDataProtector();
        var sealedContent = protector.Protect(JsonSerializer.Serialize(content), AuthOptions.LoginLinkLifetime);
        return JsonSerializer.Serialize(new Envelope(sealedContent));
    }

    /// <summary>Null once the link has expired, or if the payload isn't ours.</summary>
    public static Content? Unprotect(IDataProtectionProvider provider, string payload)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(payload);
        if (envelope?.Sealed is not { Length: > 0 } sealedContent)
        {
            return null;
        }

        try
        {
            var protector = provider.CreateProtector(_purpose).ToTimeLimitedDataProtector();
            return JsonSerializer.Deserialize<Content>(protector.Unprotect(sealedContent, out _));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static EmailMessage ToMessage(Content content) => content.AddsToAccount
        ? new(
            content.To,
            "Confirm your email for Freeside",
            $"""
            Someone signed in to a Freeside account asked to add this address to it. If that was you, open this link while signed in to that account:

            {content.Link}

            It works once, for {AuthOptions.LoginLinkLifetime.Ticks / TimeSpan.TicksPerMinute} minutes. If it wasn't you, ignore this email: nothing changes unless the link is used.
            """)
        : new(
            content.To,
            "Your Freeside sign-in link",
            $"""
            Use this link to sign in to Freeside:

            {content.Link}

            It works once, for {AuthOptions.LoginLinkLifetime.Ticks / TimeSpan.TicksPerMinute} minutes. If you didn't ask for it, you can ignore this email.
            """);

    internal sealed record Content(string To, string Link, bool AddsToAccount = false);

    private sealed record Envelope(string Sealed);
}

/// <summary>Sends queued login-link emails (the worker).</summary>
internal sealed partial class LoginLinkEmailHandler(
    IDataProtectionProvider dataProtection,
    IEmailSender sender,
    ILogger<LoginLinkEmailHandler> logger) : IOutboxHandler
{
    public string MessageType => LoginLinkEmail.MessageType;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var content = LoginLinkEmail.Unprotect(dataProtection, message.Payload);
        if (content is null)
        {
            // The link has expired, so the email would be useless. Not retried.
            LogNotSent(logger, message.Id);
            return;
        }

        await sender.SendAsync(LoginLinkEmail.ToMessage(content), cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Login-link email {OutboxId} not sent: the link expired before delivery, or the payload can't be read.")]
    private static partial void LogNotSent(ILogger logger, long outboxId);
}
