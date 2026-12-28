using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Email;

/// <summary>Which <see cref="Freeside.Core.Email.IEmailSender"/> the worker uses.</summary>
public enum EmailAdapter
{
    /// <summary>SMTP with STARTTLS. Mailpit on regtest; kept as a fallback for any SMTP relay.</summary>
    Smtp,

    /// <summary>Azure Communication Services Email with a managed identity, no secret (ADR 0017). The Azure default.</summary>
    Acs,
}

/// <summary>
/// The <c>Email</c> section. Regtest sends to Mailpit (tools/regtest/compose.yml). Azure environments
/// use Azure Communication Services (<c>Email:Adapter=Acs</c>, ADR 0017), wired by Terraform. The SMTP
/// password, if a relay is ever used, is the Key Vault secret <c>email-smtp-password</c>, never a plain setting.
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public EmailAdapter Adapter { get; set; } = EmailAdapter.Smtp;

    /// <summary>
    /// The From address, such as <c>Freeside &lt;no-reply@example.com&gt;</c>. With ACS only the address
    /// is sent: the display name comes from the domain's sender username in Azure.
    /// </summary>
    public string? From { get; set; }

    public SmtpOptions Smtp { get; set; } = new();

    public AcsEmailOptions Acs { get; set; } = new();
}

public sealed class SmtpOptions
{
    public string? Host { get; set; }

    public int Port { get; set; } = 587;

    /// <summary>STARTTLS. Required on every network but regtest.</summary>
    public bool UseTls { get; set; } = true;

    public string? Username { get; set; }

    public string? Password { get; set; }
}

public sealed class AcsEmailOptions
{
    /// <summary>The Communication Services resource's endpoint, <c>https://&lt;name&gt;.&lt;geo&gt;.communication.azure.com</c>.</summary>
    public Uri? Endpoint { get; set; }

    /// <summary>The worker's user-assigned identity. Empty means the system-assigned identity.</summary>
    public string? ManagedIdentityClientId { get; set; }
}

/// <summary>
/// Fails closed: no sender, an adapter missing its settings, or plaintext SMTP outside regtest stops
/// the worker.
/// </summary>
internal sealed class EmailOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<EmailOptions>
{
    private const string _acsHostSuffix = ".communication.azure.com";

    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.From) || !System.Net.Mail.MailAddress.TryCreate(options.From, out _))
        {
            failures.Add("Email:From is required and must be an email address.");
        }

        switch (options.Adapter)
        {
            case EmailAdapter.Smtp:
                ValidateSmtp(options.Smtp, failures);
                break;
            case EmailAdapter.Acs:
                ValidateAcs(options.Acs, failures);
                break;
            default:
                failures.Add("Email:Adapter must be Smtp or Acs.");
                break;
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private void ValidateSmtp(SmtpOptions smtp, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(smtp.Host))
        {
            failures.Add("Email:Smtp:Host is required.");
        }

        if (smtp.Port is < 1 or > 65535)
        {
            failures.Add("Email:Smtp:Port must be between 1 and 65535.");
        }

        if (string.IsNullOrEmpty(smtp.Username) != string.IsNullOrEmpty(smtp.Password))
        {
            failures.Add("Email:Smtp:Username and Email:Smtp:Password are set together or not at all.");
        }

        if (!smtp.UseTls && NetworkGuard.IsNotRegtest(bitcoin))
        {
            failures.Add("Email:Smtp:UseTls must be true on every network but regtest.");
        }
    }

    private static void ValidateAcs(AcsEmailOptions acs, List<string> failures)
    {
        // Only an Azure endpoint over HTTPS: the bearer token must never go anywhere else.
        if (acs.Endpoint is not { IsAbsoluteUri: true } endpoint
            || endpoint.Scheme != Uri.UriSchemeHttps
            || !endpoint.Host.EndsWith(_acsHostSuffix, StringComparison.OrdinalIgnoreCase)
            || endpoint.AbsolutePath != "/"
            || !string.IsNullOrEmpty(endpoint.Query))
        {
            failures.Add($"Email:Acs:Endpoint is required and must be https://<name>.<geo>{_acsHostSuffix}/.");
        }
    }
}
