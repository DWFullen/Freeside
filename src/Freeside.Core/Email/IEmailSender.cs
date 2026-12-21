namespace Freeside.Core.Email;

/// <summary>A plain-text email to one recipient.</summary>
public sealed record EmailMessage(string To, string Subject, string TextBody);

/// <summary>
/// Sends email. Called only by outbox handlers in the worker, so a message is sent if and only if
/// the change that caused it committed (docs/plans/phase-0.md, PR 7).
/// </summary>
public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}
