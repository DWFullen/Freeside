using System.Net;
using System.Net.Mail;
using Freeside.Core.Email;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Email;

/// <summary>
/// <see cref="IEmailSender"/> over SMTP with STARTTLS, using the BCL client: enough for Mailpit and
/// for a provider's SMTP relay on port 587, with no extra dependency.
/// </summary>
internal sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var settings = options.Value;

        using var mail = new MailMessage(new MailAddress(settings.From!), new MailAddress(message.To))
        {
            Subject = message.Subject,
            Body = message.TextBody,
            IsBodyHtml = false,
        };
        using var client = new SmtpClient(settings.Smtp.Host, settings.Smtp.Port)
        {
            EnableSsl = settings.Smtp.UseTls,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = string.IsNullOrEmpty(settings.Smtp.Username)
                ? null
                : new NetworkCredential(settings.Smtp.Username, settings.Smtp.Password),
        };
        await client.SendMailAsync(mail, cancellationToken).ConfigureAwait(false);
    }
}
