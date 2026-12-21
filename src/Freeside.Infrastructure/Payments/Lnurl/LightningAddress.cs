using System.Text.RegularExpressions;

namespace Freeside.Infrastructure.Payments.Lnurl;

/// <summary>
/// A Lightning Address (LUD-16), <c>name@domain</c>: the <c>lnurl-verify</c> rail's account. Only
/// the address's own domain is ever contacted for its LNURL-pay endpoint.
/// </summary>
public sealed partial record LightningAddress
{
    private LightningAddress(string name, string host)
    {
        Name = name;
        Host = host;
    }

    public string Name { get; }

    /// <summary>The domain, lowercase; with a port only when loopback is allowed (regtest tests).</summary>
    public string Host { get; }

    public static bool TryParse(string? value, bool allowLoopback, out LightningAddress? address)
    {
        address = null;
        if (value is null || value.Length > 320)
        {
            return false;
        }

        var match = Format().Match(value.Trim().ToLowerInvariant());
        if (!match.Success)
        {
            return false;
        }

        var host = match.Groups["host"].Value;
        if (host.Contains(':', StringComparison.Ordinal) && !(allowLoopback && host.StartsWith("127.0.0.1:", StringComparison.Ordinal)))
        {
            return false;
        }

        address = new LightningAddress(match.Groups["name"].Value, host);
        return true;
    }

    /// <summary>The LUD-16 LNURL-pay endpoint: https, or http only to loopback in tests.</summary>
    public Uri PayEndpoint(bool allowLoopback) =>
        new($"{(allowLoopback && Host.StartsWith("127.0.0.1:", StringComparison.Ordinal) ? "http" : "https")}://{Host}/.well-known/lnurlp/{Name}");

    public override string ToString() => $"{Name}@{Host}";

    [GeneratedRegex(@"^(?<name>[a-z0-9\-_.+]{1,64})@(?<host>(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}|127\.0\.0\.1:[0-9]{2,5})$", RegexOptions.CultureInvariant)]
    private static partial Regex Format();
}
