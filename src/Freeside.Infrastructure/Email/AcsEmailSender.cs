using Azure;
using Azure.Communication.Email;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CoreEmailMessage = Freeside.Core.Email.EmailMessage;
using IEmailSender = Freeside.Core.Email.IEmailSender;

namespace Freeside.Infrastructure.Email;

/// <summary>
/// <see cref="IEmailSender"/> over Azure Communication Services Email (ADR 0017), authenticated with
/// the worker's managed identity, so there is no key or password anywhere.
/// </summary>
/// <remarks>
/// <para>
/// The send returns once ACS has accepted the message (<see cref="WaitUntil.Started"/>). Polling for
/// delivery would spend the per-subscription status quota and hold the outbox lease; delivery
/// failures show in ACS's own logs instead.
/// </para>
/// <para>
/// The SDK makes one attempt. A failure, including a 429 when the sending quota is used up, throws,
/// and the outbox retries with its own backoff, which keeps each attempt well inside the lease. Like
/// SMTP, this is at-least-once: a crash between ACS accepting the message and the outbox recording
/// it can send it twice.
/// </para>
/// <para>
/// Engagement tracking is off on every message (privacy.md): no open or click tracking.
/// </para>
/// </remarks>
internal sealed partial class AcsEmailSender : IEmailSender
{
    private readonly EmailClient _client;
    private readonly string _from;
    private readonly ILogger<AcsEmailSender> _logger;

    public AcsEmailSender(IOptions<EmailOptions> options, ILogger<AcsEmailSender> logger)
        : this(options, logger, Credential(options), transport: null)
    {
    }

    /// <summary>Tests pass a credential and an HTTP transport so nothing reaches Azure.</summary>
    internal AcsEmailSender(IOptions<EmailOptions> options, ILogger<AcsEmailSender> logger, TokenCredential credential, HttpPipelineTransport? transport)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        var settings = options.Value;
        var clientOptions = new EmailClientOptions();
        clientOptions.Retry.MaxRetries = 0;
        clientOptions.Retry.NetworkTimeout = TimeSpan.FromSeconds(30);
        clientOptions.Diagnostics.IsLoggingContentEnabled = false; // bodies carry login links
        if (transport is not null)
        {
            clientOptions.Transport = transport;
        }

        _client = new EmailClient(settings.Acs.Endpoint!, credential, clientOptions);

        // ACS takes a bare address; the display name is the sender username's, set in Terraform.
        _from = new System.Net.Mail.MailAddress(settings.From!).Address;
        _logger = logger;
    }

    public async Task SendAsync(CoreEmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var email = new EmailMessage(
            _from,
            new EmailRecipients([new EmailAddress(message.To)]),
            new EmailContent(message.Subject) { PlainText = message.TextBody })
        {
            UserEngagementTrackingDisabled = true,
        };

        var operation = await _client.SendAsync(WaitUntil.Started, email, cancellationToken).ConfigureAwait(false);

        // The operation ID finds the message in ACS's logs. The recipient is not logged (privacy.md).
        Accepted(_logger, operation.Id);
    }

    private static ManagedIdentityCredential Credential(IOptions<EmailOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var clientId = options.Value.Acs.ManagedIdentityClientId;
        return new ManagedIdentityCredential(string.IsNullOrWhiteSpace(clientId)
            ? ManagedIdentityId.SystemAssigned
            : ManagedIdentityId.FromUserAssignedClientId(clientId));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Azure Communication Services accepted an email (operation {OperationId}).")]
    private static partial void Accepted(ILogger logger, string operationId);
}
