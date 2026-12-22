using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Onboarding;

public enum SiteCheck
{
    Verified = 1,
    Missing = 2,
    Unreachable = 3,
}

/// <summary>
/// Proves an applicant controls an HTTPS host (#75): the host must serve the application's token at
/// <c>https://{host}/.well-known/freeside-verify.txt</c>. The same host later serves the developer's
/// NIP-05 pin (payments.md §5.2). Fetches are HTTPS only, no redirects, 5 s, 4 KiB, public
/// addresses only (the client is set up with <c>OutboundAddressGuard</c>).
/// </summary>
public sealed partial class SiteVerifier(IHttpClientFactory httpClients, ILogger<SiteVerifier> logger)
{
    public const string HttpClientName = "site-verification";
    public const string WellKnownPath = "/.well-known/freeside-verify.txt";
    public const string Prefix = "freeside-verify=";

    private const int _maxBytes = 4096;
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);
    private static readonly IdnMapping _idn = new();

    /// <summary>A fresh 128-bit token, hex.</summary>
    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The line to publish.</summary>
    public static string Line(string token) => Prefix + token;

    /// <summary>
    /// Normalizes a host the applicant typed: lowercase ASCII (punycode), no scheme, path or port,
    /// at least one dot, not an IP address, and not one of the platform's own hosts.
    /// </summary>
    public static string? NormalizeHost(string? input, string platformHost)
    {
        var host = (input ?? "").Trim().ToLowerInvariant();
        if (host.StartsWith("https://", StringComparison.Ordinal))
        {
            host = host["https://".Length..];
        }

        host = host.TrimEnd('/');
        if (host.Length is 0 or > Core.Onboarding.DeveloperApplication.MaxSiteLength || host.IndexOfAny(['/', ':', '@', '?', '#', ' ', '\\']) >= 0)
        {
            return null;
        }

        try
        {
            host = _idn.GetAscii(host);
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (!host.Contains('.', StringComparison.Ordinal) || IPAddress.TryParse(host, out _) || Uri.CheckHostName(host) != UriHostNameType.Dns)
        {
            return null;
        }

        // A pin on the platform's own host would put the key back in our hands (payments.md §5.2).
        var platform = platformHost.ToLowerInvariant();
        return host == platform || host.EndsWith("." + platform, StringComparison.Ordinal) ? null : host;
    }

    public async Task<SiteCheck> CheckAsync(string host, string token, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var response = await httpClients.CreateClient(HttpClientName)
                .GetAsync(new Uri($"https://{host}{WellKnownPath}"), HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogStatus(logger, host, (int)response.StatusCode);
                return (int)response.StatusCode >= 500 ? SiteCheck.Unreachable : SiteCheck.Missing;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[_maxBytes + 1];
            var total = 0;
            int read;
            while (total <= _maxBytes && (read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            if (total > _maxBytes)
            {
                LogFailed(logger, host, "too-large");
                return SiteCheck.Missing;
            }

            var expected = Line(token);
            var found = Encoding.UTF8.GetString(buffer, 0, total)
                .Split('\n')
                .Any(line => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(line.Trim()), Encoding.UTF8.GetBytes(expected)));
            return found ? SiteCheck.Verified : SiteCheck.Missing;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogFailed(logger, host, "unreachable");
            return SiteCheck.Unreachable;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Site verification for {Host} failed (HTTP {Status}).")]
    private static partial void LogStatus(ILogger logger, string host, int status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Site verification for {Host} failed ({Reason}).")]
    private static partial void LogFailed(ILogger logger, string host, string reason);
}
