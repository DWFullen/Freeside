using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Rates;

/// <summary>
/// <c>Payments:Rates</c>: where checkout gets the BTC/USD rate when <c>Payments:RateAdapter</c> is
/// <c>Exchanges</c> (#14, #90). One source sets the rate; a second only checks it.
/// </summary>
public sealed class RateOptions
{
    public const string SectionName = "Payments:Rates";
    public const string Kraken = "kraken";
    public const string Coinbase = "coinbase";

    /// <summary>The exchange whose last trade price every order is locked at.</summary>
    public string Primary { get; set; } = Kraken;

    /// <summary>
    /// A second exchange that only checks the primary: if they differ by more than
    /// <see cref="MaxDeviationBps"/>, checkout is refused. Empty: no check.
    /// </summary>
    public string? Check { get; set; } = Coinbase;

    /// <summary>The most the two exchanges may differ, in basis points of the primary's rate.</summary>
    public int MaxDeviationBps { get; set; } = 200;

    /// <summary>How long one fetched rate is used for new orders.</summary>
    public TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public Uri KrakenBaseUrl { get; set; } = new("https://api.kraken.com");

    public Uri CoinbaseBaseUrl { get; set; } = new("https://api.exchange.coinbase.com");
}

internal sealed class RateOptionsValidator : IValidateOptions<RateOptions>
{
    public ValidateOptionsResult Validate(string? name, RateOptions options)
    {
        var failures = new List<string>();
        if (options.Primary is not (RateOptions.Kraken or RateOptions.Coinbase))
        {
            failures.Add($"Payments:Rates:Primary must be '{RateOptions.Kraken}' or '{RateOptions.Coinbase}'.");
        }

        if (!string.IsNullOrEmpty(options.Check) && (options.Check is not (RateOptions.Kraken or RateOptions.Coinbase) || options.Check == options.Primary))
        {
            failures.Add("Payments:Rates:Check must be the other exchange, or empty.");
        }

        if (options.MaxDeviationBps is < 1 or > 2_000)
        {
            failures.Add("Payments:Rates:MaxDeviationBps must be between 1 and 2,000.");
        }

        if (options.CacheFor < TimeSpan.Zero || options.CacheFor > TimeSpan.FromMinutes(2))
        {
            failures.Add("Payments:Rates:CacheFor must be between 0 and 2 minutes.");
        }

        if (options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout > TimeSpan.FromSeconds(30))
        {
            failures.Add("Payments:Rates:RequestTimeout must be more than 0 and at most 30 seconds.");
        }

        foreach (var url in new[] { options.KrakenBaseUrl, options.CoinbaseBaseUrl })
        {
            if (url is not { IsAbsoluteUri: true } || url.Scheme != Uri.UriSchemeHttps)
            {
                failures.Add("Payments:Rates exchange URLs must be absolute https URLs.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
