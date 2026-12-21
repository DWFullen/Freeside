using System.Globalization;
using System.Text.Json;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Rates;

/// <summary>
/// The BTC/USD rate from public exchange tickers (#14, #90; AGENTS.md §4.3). The primary
/// exchange's last trade price sets the rate. A second exchange checks it: if they disagree by
/// more than <see cref="RateOptions.MaxDeviationBps"/>, checkout is refused, because one of them is
/// wrong and the app can't tell which. There is no fallback to another source. When the primary
/// fails, checkout fails and a Critical line is logged for the alert. When only the check fails,
/// the primary's rate is used and recorded as unchecked.
/// </summary>
/// <remarks>
/// The app locks one rate per order and creates every rail's invoice in sats at that rate, so the
/// rails never quote against each other. The tickers are public and keyless; the requests say
/// nothing about the merchant or the buyer.
/// </remarks>
internal sealed partial class ExchangeRateSource(
    IHttpClientFactory httpClients,
    IOptionsMonitor<RateOptions> options,
    TimeProvider time,
    ILogger<ExchangeRateSource> logger) : IRateSource, IDisposable
{
    public const string HttpClientName = "rates";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ExchangeRate? _cached;

    public async Task<ExchangeRate> GetUsdRateAsync(CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue;
        if (Fresh(settings) is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Fresh(settings) is { } again)
            {
                return again;
            }

            var rate = await FetchCheckedAsync(settings, cancellationToken).ConfigureAwait(false);
            _cached = rate;
            return rate;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private ExchangeRate? Fresh(RateOptions settings) =>
        _cached is { } rate && time.GetUtcNow() - rate.AsOf < settings.CacheFor ? rate : null;

    private async Task<ExchangeRate> FetchCheckedAsync(RateOptions settings, CancellationToken cancellationToken)
    {
        var check = string.IsNullOrEmpty(settings.Check) ? null : settings.Check;
        var primaryTask = FetchAsync(settings.Primary, settings, cancellationToken);
        var checkTask = check is null ? null : FetchAsync(check, settings, cancellationToken);

        string primary;
        try
        {
            primary = await primaryTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFetchFailure(ex, cancellationToken))
        {
            LogPrimaryFailed(logger, settings.Primary, ex);
            await Observe(checkTask).ConfigureAwait(false);
            throw new RateUnavailableException($"The {settings.Primary} rate is unavailable.", ex);
        }

        var asOf = time.GetUtcNow();
        var rate = new ExchangeRate(primary, Currency.Usd, settings.Primary, asOf);
        if (checkTask is null)
        {
            return rate;
        }

        try
        {
            var checkRate = new ExchangeRate(await checkTask.ConfigureAwait(false), Currency.Usd, check!, asOf);
            var deviation = rate.DeviationBps(checkRate);
            if (deviation > settings.MaxDeviationBps)
            {
                LogDisagree(logger, settings.Primary, rate.Rate, check!, checkRate.Rate, deviation);
                throw new RateUnavailableException($"{settings.Primary} and {check} disagree by {deviation} bps.");
            }

            return new ExchangeRate(primary, Currency.Usd, $"{settings.Primary} (checked: {check})", asOf);
        }
        catch (Exception ex) when (IsFetchFailure(ex, cancellationToken))
        {
            LogCheckFailed(logger, check!, ex);
            return rate;
        }
    }

    private async Task<string> FetchAsync(string exchange, RateOptions settings, CancellationToken cancellationToken)
    {
        var url = exchange == RateOptions.Kraken
            ? new Uri(settings.KrakenBaseUrl, "/0/public/Ticker?pair=XBTUSD")
            : new Uri(settings.CoinbaseBaseUrl, "/products/BTC-USD/ticker");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.RequestTimeout);
        var client = httpClients.CreateClient(HttpClientName);
        using var response = await client.GetAsync(url, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);
        var price = exchange == RateOptions.Kraken ? KrakenPrice(json.RootElement) : CoinbasePrice(json.RootElement);

        // Validates the shape (plain decimal, more than zero) before anything uses it.
        _ = new ExchangeRate(price, Currency.Usd, exchange, DateTimeOffset.UnixEpoch);
        return price;
    }

    /// <summary><c>{"error":[],"result":{"XXBTZUSD":{"c":["&lt;price&gt;","&lt;volume&gt;"],…}}}</c></summary>
    internal static string KrakenPrice(JsonElement root)
    {
        if (root.TryGetProperty("error", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            throw new FormatException("Kraken returned an error: " + errors[0].GetString());
        }

        var pairs = root.GetProperty("result").EnumerateObject().ToList();
        if (pairs.Count != 1)
        {
            throw new FormatException($"Kraken returned {pairs.Count} pairs; expected one.");
        }

        return pairs[0].Value.GetProperty("c")[0].GetString() ?? throw new FormatException("Kraken returned no last trade price.");
    }

    /// <summary><c>{"price":"&lt;price&gt;","bid":…,"ask":…,"time":…}</c></summary>
    internal static string CoinbasePrice(JsonElement root) =>
        root.GetProperty("price").GetString() ?? throw new FormatException("Coinbase returned no price.");

    private static bool IsFetchFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or FormatException or JsonException or KeyNotFoundException or InvalidOperationException
            or IndexOutOfRangeException or ArgumentException
        || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static async Task Observe(Task<string>? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The primary already failed; the check's outcome no longer matters.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Rate source {Exchange} failed. Checkout is refused until it recovers; there is no fallback source.")]
    private static partial void LogPrimaryFailed(ILogger logger, string exchange, Exception exception);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Rate sources disagree: {Primary} {PrimaryRate} vs {Check} {CheckRate} USD/BTC ({Deviation} bps). Checkout is refused.")]
    private static partial void LogDisagree(ILogger logger, string primary, string primaryRate, string check, string checkRate, long deviation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate check source {Exchange} failed; orders are locked at the primary's rate, recorded as unchecked.")]
    private static partial void LogCheckFailed(ILogger logger, string exchange, Exception exception);
}
