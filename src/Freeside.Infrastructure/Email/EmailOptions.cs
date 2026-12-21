using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Email;

/// <summary>
/// The <c>Email</c> section. Regtest sends to Mailpit (tools/regtest/compose.yml).
/// PLACEHOLDER(email-provider): the provider, sending domain and SMTP credentials for uat and prod.
/// The password is the Key Vault secret <c>email-smtp-password</c>, never a plain setting.
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>The From address, such as <c>Freeside &lt;no-reply@example.com&gt;</c>.</summary>
    public string? From { get; set; }

    public SmtpOptions Smtp { get; set; } = new();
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

/// <summary>Fails closed: no sender, no host, or plaintext SMTP outside regtest stops the worker.</summary>
internal sealed class EmailOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<EmailOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.From) || !System.Net.Mail.MailAddress.TryCreate(options.From, out _))
        {
            failures.Add("Email:From is required and must be an email address.");
        }

        if (string.IsNullOrWhiteSpace(options.Smtp.Host))
        {
            failures.Add("Email:Smtp:Host is required.");
        }

        if (options.Smtp.Port is < 1 or > 65535)
        {
            failures.Add("Email:Smtp:Port must be between 1 and 65535.");
        }

        if (string.IsNullOrEmpty(options.Smtp.Username) != string.IsNullOrEmpty(options.Smtp.Password))
        {
            failures.Add("Email:Smtp:Username and Email:Smtp:Password are set together or not at all.");
        }

        if (!options.Smtp.UseTls && NetworkGuard.IsNotRegtest(bitcoin))
        {
            failures.Add("Email:Smtp:UseTls must be true on every network but regtest.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
