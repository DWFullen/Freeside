using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>The <c>Payouts:Signed</c> section: signed payout configs (#87, payments.md).</summary>
public sealed class SignedPayoutOptions
{
    public const string SectionName = "Payouts:Signed";
    public const string FakeRelays = "Fake";
    public const string WebSocketRelays = "WebSocket";

    /// <summary>The canonical host configs must name (payments.md §3.1, D18): <c>freesidegames.com</c> in production.</summary>
    public string? Host { get; set; }

    /// <summary>The P4 delay: a new config's <c>not_before</c> must be at least this far after submission.</summary>
    public TimeSpan ChangeDelay { get; set; } = TimeSpan.FromHours(72);

    public TimeSpan Nip05Timeout { get; set; } = TimeSpan.FromSeconds(5);

    public int Nip05MaxBytes { get; set; } = 64 * 1024;

    /// <summary>A good pin is reused, in memory only, for this long.</summary>
    public TimeSpan PinCacheFor { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>When the developer's site can't be reached, the last good pin is used for this long.</summary>
    public TimeSpan PinStaleFor { get; set; } = TimeSpan.FromHours(24);

    /// <summary><c>WebSocket</c>, <c>Fake</c> (regtest only), or unset: configs can't be accepted.</summary>
    public string? RelayAdapter { get; set; }

    /// <summary>PLACEHOLDER(nostr-relays): wss:// URLs, at least 3 operators (payments.md §6.2).</summary>
    public List<string> Relays { get; set; } = [];

    /// <summary>Relays that must answer OK before a config is accepted.</summary>
    public int MinRelayOks { get; set; } = 2;

    public TimeSpan RelayTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the worker compares relays with the platform's configs (§6.3).</summary>
    public TimeSpan WatchEvery { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How often the worker republishes every chain (§6.2).</summary>
    public TimeSpan RepublishEvery { get; set; } = TimeSpan.FromDays(1);
}

internal sealed class SignedPayoutOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<SignedPayoutOptions>
{
    public ValidateOptionsResult Validate(string? name, SignedPayoutOptions options)
    {
        var failures = new List<string>();
        var regtest = IsRegtest();
        if (string.IsNullOrWhiteSpace(options.Host))
        {
            failures.Add("Payouts:Signed:Host is required: the canonical host payout configs are signed for.");
        }

        if (options.ChangeDelay < TimeSpan.FromHours(72) && !regtest)
        {
            failures.Add("Payouts:Signed:ChangeDelay is at least 72 hours (project.md P4).");
        }

        if (options.Nip05Timeout <= TimeSpan.Zero || options.Nip05Timeout > TimeSpan.FromSeconds(30) || options.Nip05MaxBytes is < 1_024 or > 1_048_576)
        {
            failures.Add("Payouts:Signed:Nip05Timeout or Nip05MaxBytes is out of range.");
        }

        if (options.PinCacheFor <= TimeSpan.Zero || options.PinStaleFor < options.PinCacheFor || options.PinStaleFor > TimeSpan.FromHours(24))
        {
            failures.Add("Payouts:Signed:PinCacheFor must be positive, and PinStaleFor between it and 24 hours.");
        }

        switch (options.RelayAdapter)
        {
            case null or "":
                break;
            case SignedPayoutOptions.FakeRelays:
                break;
            case SignedPayoutOptions.WebSocketRelays:
                if (options.Relays.Count < 3 || options.Relays.Any(r => !Uri.TryCreate(r, UriKind.Absolute, out var u) || !(u.Scheme == "wss" || (regtest && u.Scheme == "ws"))))
                {
                    failures.Add("Payouts:Signed:Relays needs at least 3 wss:// relays (payments.md §6.2).");
                }

                break;
            default:
                failures.Add($"Payouts:Signed:RelayAdapter must be '{SignedPayoutOptions.WebSocketRelays}', '{SignedPayoutOptions.FakeRelays}' or unset.");
                break;
        }

        if (options.MinRelayOks < 1 || (!regtest && options.MinRelayOks < 2))
        {
            failures.Add("Payouts:Signed:MinRelayOks is at least 2.");
        }

        if (options.RelayTimeout <= TimeSpan.Zero || options.WatchEvery <= TimeSpan.Zero || options.RepublishEvery <= TimeSpan.Zero)
        {
            failures.Add("Payouts:Signed relay timings must be positive.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // An invalid network is Bitcoin's validator's error to report; here it only means "not regtest".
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
