using Freeside.Core.Bitcoin;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Accounts;

/// <summary>
/// The <c>Auth</c> section. Regtest uses <c>http://localhost:5080</c> and the RP ID <c>localhost</c>.
/// Production uses <c>https://freesidegames.com</c> and the RP ID <c>freesidegames.com</c>
/// (appsettings.Production.json; D18, ADR 0011). The RP ID is as permanent as the Lightning Login
/// host: changing it orphans every registered passkey.
/// </summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>How long an email login link works. Fixed by docs/plans/phase-0.md, PR 7.</summary>
    public static readonly TimeSpan LoginLinkLifetime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The site's origin, such as <c>https://freesidegames.com</c>. Login links are built from it,
    /// never from the request's Host header, and it is the only origin passkeys accept.
    /// </summary>
    public string? PublicOrigin { get; set; }

    public PasskeySettings Passkeys { get; set; } = new();

    public LoginLinkSettings LoginLinks { get; set; } = new();

    public RateLimitSettings RateLimit { get; set; } = new();

    public Uri GetPublicOrigin() => new(PublicOrigin!, UriKind.Absolute);

    public sealed class PasskeySettings
    {
        /// <summary>The WebAuthn relying party ID. Required: never taken from the Host header.</summary>
        public string? ServerDomain { get; set; }
    }

    public sealed class LoginLinkSettings
    {
        /// <summary>Links sent to one address per <see cref="PerEmailWindow"/>. Further requests send nothing.</summary>
        public int PerEmailLimit { get; set; } = 3;

        public TimeSpan PerEmailWindow { get; set; } = TimeSpan.FromMinutes(15);
    }

    public sealed class RateLimitSettings
    {
        /// <summary>Sign-in POSTs (link requests, link confirmations, passkey steps) per client IP per window.</summary>
        public int PermitLimit { get; set; } = 20;

        public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(10);
    }
}

/// <summary>Fails closed on anything but an explicit, consistent origin and RP ID (AGENTS.md §2, invariant 15).</summary>
internal sealed class AuthOptionsValidator(IOptions<BitcoinOptions> bitcoin) : IValidateOptions<AuthOptions>
{
    public ValidateOptionsResult Validate(string? name, AuthOptions options)
    {
        var failures = new List<string>();
        var strict = NetworkGuard.IsNotRegtest(bitcoin);

        Uri? origin = null;
        if (!Uri.TryCreate(options.PublicOrigin, UriKind.Absolute, out origin)
            || origin.Scheme is not ("http" or "https")
            || origin.AbsolutePath != "/"
            || !string.IsNullOrEmpty(origin.Query)
            || !string.IsNullOrEmpty(origin.Fragment)
            || !string.IsNullOrEmpty(origin.UserInfo))
        {
            failures.Add("Auth:PublicOrigin is required: an http or https origin with no path, such as https://freesidegames.com.");
            origin = null;
        }
        else if (strict && (origin.Scheme != "https" || origin.IsLoopback))
        {
            failures.Add("Auth:PublicOrigin must be https and not localhost on every network but regtest.");
        }

        var rpId = options.Passkeys.ServerDomain;
        if (string.IsNullOrWhiteSpace(rpId) || rpId.Trim() != rpId || rpId.Contains(':', StringComparison.Ordinal) || rpId.Contains('/', StringComparison.Ordinal))
        {
            failures.Add("Auth:Passkeys:ServerDomain is required: a host name such as freesidegames.com.");
        }
        else
        {
            if (origin is not null
                && !string.Equals(origin.Host, rpId, StringComparison.OrdinalIgnoreCase)
                && !origin.Host.EndsWith("." + rpId, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add("Auth:Passkeys:ServerDomain must be the host of Auth:PublicOrigin or a parent domain of it.");
            }

            if (strict && string.Equals(rpId, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add("Auth:Passkeys:ServerDomain can't be localhost on any network but regtest.");
            }
        }

        if (options.LoginLinks.PerEmailLimit < 1 || options.LoginLinks.PerEmailWindow <= TimeSpan.Zero)
        {
            failures.Add("Auth:LoginLinks:PerEmailLimit must be at least 1 and PerEmailWindow positive.");
        }

        if (options.RateLimit.PermitLimit < 1 || options.RateLimit.Window <= TimeSpan.Zero)
        {
            failures.Add("Auth:RateLimit:PermitLimit must be at least 1 and Window positive.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
