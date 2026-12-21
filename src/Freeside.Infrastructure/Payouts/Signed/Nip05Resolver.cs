using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payouts.Signed;

public enum PinStatus
{
    /// <summary>The identifier's key is the one expected (live, or cached within the rules).</summary>
    Match = 1,

    /// <summary>The site answered definitively with something else: refuse at once.</summary>
    Mismatch = 2,

    /// <summary>The site can't be reached and there's no usable last good pin: refuse.</summary>
    Unavailable = 3,
}

/// <param name="Stale">Matched on a last good pin because the site can't be reached right now.</param>
public sealed record PinCheck(PinStatus Status, string Reason, bool Stale = false);

/// <summary>
/// Resolves a NIP-05 pin live (payments.md §4.2): HTTPS only, no redirects, 5 s, 64 KiB, public
/// addresses only. Good pins are cached in this process's memory, never in the database, where a
/// database writer could poison them. When the site can't be reached the last good pin is used
/// for up to a day; a definitive wrong answer refuses at once and drops the cache.
/// </summary>
public sealed partial class Nip05Resolver(
    IHttpClientFactory httpClients,
    IOptionsMonitor<SignedPayoutOptions> options,
    TimeProvider time,
    ILogger<Nip05Resolver> logger)
{
    public const string HttpClientName = "nip05";

    private readonly ConcurrentDictionary<string, (string PubKey, DateTimeOffset At)> _good = new(StringComparer.Ordinal);

    /// <summary>Checks that <paramref name="identifier"/> pins <paramref name="pubKey"/>.</summary>
    public async Task<PinCheck> CheckAsync(Nip05Identifier identifier, string pubKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        var settings = options.CurrentValue;
        var key = identifier.ToString();
        var now = time.GetUtcNow();
        if (_good.TryGetValue(key, out var cached) && now - cached.At < settings.PinCacheFor)
        {
            return Compare(cached.PubKey, pubKey);
        }

        Resolved resolved;
        try
        {
            resolved = await ResolveAsync(identifier, settings, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            resolved = new Resolved(null, "unreachable");
        }

        if (resolved.PubKey is { } live)
        {
            _good[key] = (live, now);
            return Compare(live, pubKey);
        }

        if (resolved.Definitive)
        {
            _good.TryRemove(key, out _);
            LogMismatch(logger, key, resolved.Reason);
            return new PinCheck(PinStatus.Mismatch, resolved.Reason);
        }

        if (_good.TryGetValue(key, out var last) && now - last.At < settings.PinStaleFor)
        {
            LogStale(logger, key, resolved.Reason, now - last.At);
            var stale = Compare(last.PubKey, pubKey);
            return stale with { Stale = stale.Status == PinStatus.Match };
        }

        LogUnavailable(logger, key, resolved.Reason);
        return new PinCheck(PinStatus.Unavailable, resolved.Reason);
    }

    /// <summary>Drops a cached pin (a binding changed, or a test).</summary>
    public void Forget(Nip05Identifier identifier) => _good.TryRemove(identifier?.ToString() ?? "", out _);

    private static PinCheck Compare(string pinned, string expected) =>
        string.Equals(pinned, expected, StringComparison.Ordinal)
            ? new PinCheck(PinStatus.Match, "match")
            : new PinCheck(PinStatus.Mismatch, "other-key");

    private async Task<Resolved> ResolveAsync(Nip05Identifier identifier, SignedPayoutOptions settings, CancellationToken cancellationToken)
    {
        var url = new Uri($"https://{identifier.Domain}/.well-known/nostr.json?name={Uri.EscapeDataString(identifier.LocalPart)}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Nip05Timeout);
        using var response = await httpClients.CreateClient(HttpClientName)
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

        // NIP-05 forbids redirects; a redirect is a definitive wrong answer, not an outage.
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            return new Resolved(null, "redirect");
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
        {
            return new Resolved(null, "unreachable");
        }

        if (!response.IsSuccessStatusCode)
        {
            return new Resolved(null, $"http-{(int)response.StatusCode}");
        }

        var body = await ReadCappedAsync(response, settings.Nip05MaxBytes, timeout.Token).ConfigureAwait(false);
        if (body is null)
        {
            return new Resolved(null, "too-large");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("names", out var names)
                && names.ValueKind == JsonValueKind.Object
                && names.TryGetProperty(identifier.LocalPart, out var value)
                && value.ValueKind == JsonValueKind.String
                && NostrEvent.IsHex(value.GetString(), 32))
            {
                return new Resolved(value.GetString(), "match");
            }

            return new Resolved(null, "name-missing");
        }
        catch (JsonException)
        {
            return new Resolved(null, "malformed");
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private sealed record Resolved(string? PubKey, string Reason)
    {
        public bool Definitive => PubKey is null && Reason != "unreachable";
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "NIP-05 pin for {Identifier} doesn't match ({Reason}). That developer's checkout is refused.")]
    private static partial void LogMismatch(ILogger logger, string identifier, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NIP-05 pin for {Identifier} can't be fetched ({Reason}); using the last good pin from {Age} ago.")]
    private static partial void LogStale(ILogger logger, string identifier, string reason, TimeSpan age);

    [LoggerMessage(Level = LogLevel.Error, Message = "NIP-05 pin for {Identifier} can't be fetched ({Reason}) and there's no usable last good pin. That developer's checkout is refused.")]
    private static partial void LogUnavailable(ILogger logger, string identifier, string reason);
}
