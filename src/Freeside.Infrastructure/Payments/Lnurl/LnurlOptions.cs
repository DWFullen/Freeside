using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Lnurl;

/// <summary>The <c>Lnurl</c> section: outbound limits for the LUD-21 rail (#93, payments.md §8.3).</summary>
public sealed class LnurlOptions
{
    public const string SectionName = "Lnurl";

    /// <summary>Per request to a developer's Lightning provider (payments.md §8.3: 5 s).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Largest response read from a provider (payments.md §4.2: 64 KiB).</summary>
    public int MaxResponseBytes { get; set; } = 64 * 1024;

    /// <summary>How often the worker polls open invoices' <c>verify</c> URLs.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>After a BOLT11 invoice's expiry, how long it's still polled before it's reported expired.</summary>
    public TimeSpan ExpiryGrace { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Regtest only: allow <c>http</c> and loopback addresses, for the fake LNURL server in tests.
    /// Everywhere else providers must be https on public addresses (SSRF protection).
    /// </summary>
    public bool AllowLoopback { get; set; }
}

internal sealed class LnurlOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<LnurlOptions>
{
    public ValidateOptionsResult Validate(string? name, LnurlOptions options)
    {
        var failures = new List<string>();
        if (options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout > TimeSpan.FromSeconds(30))
        {
            failures.Add("Lnurl:RequestTimeout must be more than 0 and at most 30 seconds.");
        }

        if (options.MaxResponseBytes is < 1_024 or > 1_048_576)
        {
            failures.Add("Lnurl:MaxResponseBytes must be between 1 KiB and 1 MiB.");
        }

        if (options.PollInterval <= TimeSpan.Zero || options.ExpiryGrace < TimeSpan.Zero)
        {
            failures.Add("Lnurl:PollInterval must be more than 0 and Lnurl:ExpiryGrace not negative.");
        }

        if (options.AllowLoopback && !IsRegtest())
        {
            failures.Add("Lnurl:AllowLoopback is allowed only on regtest.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private bool IsRegtest()
    {
        try
        {
            return BitcoinNetworkParser.TryParse(bitcoin.Value.Network, out var network) && network == BitcoinNetwork.Regtest;
        }
        catch (OptionsValidationException)
        {
            return false;
        }
    }
}
