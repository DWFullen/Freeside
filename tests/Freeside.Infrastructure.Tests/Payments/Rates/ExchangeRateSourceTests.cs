using System.Net;
using System.Text;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments.Rates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Payments.Rates;

/// <summary>
/// The exchange rate source (#14, #90; AGENTS.md §4.3): the primary sets the rate, the second
/// exchange only checks it, disagreement or a dead primary refuses checkout, and the source is
/// recorded on every rate. No fallback.
/// </summary>
public sealed class ExchangeRateSourceTests
{
    private const string _kraken = """{"error":[],"result":{"XXBTZUSD":{"a":["100010.0","1","1.000"],"b":["99990.0","1","1.000"],"c":["100000.10000","0.0005"]}}}""";
    private const string _coinbase = """{"ask":"100050.01","bid":"100049.99","volume":"1","trade_id":1,"price":"100050.00","size":"0.1","time":"2026-12-21T12:00:00Z"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_primary_sets_the_rate_and_the_check_is_recorded()
    {
        var http = new Exchanges { Kraken = _kraken, Coinbase = _coinbase };
        using var source = Source(http);

        var rate = await source.GetUsdRateAsync(Ct);

        Assert.Equal("100000.10000", rate.Rate);
        Assert.Equal(Currency.Usd, rate.Quote);
        Assert.Equal("kraken (checked: coinbase)", rate.Source);
        Assert.Equal(TimeSpan.Zero, rate.AsOf.Offset);
        Assert.Contains("/0/public/Ticker?pair=XBTUSD", http.Requested, StringComparer.Ordinal);
        Assert.Contains("/products/BTC-USD/ticker", http.Requested, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Exchanges_that_disagree_refuse_checkout()
    {
        using var source = Source(new Exchanges { Kraken = _kraken, Coinbase = _coinbase.Replace("100050.00", "103000.00", StringComparison.Ordinal) });

        await Assert.ThrowsAsync<RateUnavailableException>(() => source.GetUsdRateAsync(Ct));
    }

    [Fact]
    public async Task A_disagreement_just_inside_the_limit_is_accepted()
    {
        // 2% of 100000.10 is 2000.002; 102000.10 is 199.99... bps above, rounded up to 200.
        using var source = Source(new Exchanges { Kraken = _kraken, Coinbase = _coinbase.Replace("100050.00", "102000.10", StringComparison.Ordinal) });

        Assert.Equal("100000.10000", (await source.GetUsdRateAsync(Ct)).Rate);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"error":["EService:Unavailable"],"result":{}}""")]
    [InlineData("""{"error":[],"result":{"XXBTZUSD":{"c":["-5","1"]}}}""")]
    [InlineData("""{"error":[],"result":{"XXBTZUSD":{"c":["1e5","1"]}}}""")]
    [InlineData("not json")]
    public async Task A_dead_or_broken_primary_refuses_checkout_with_no_fallback(string? kraken)
    {
        var http = new Exchanges { Kraken = kraken, Coinbase = _coinbase };
        using var source = Source(http);

        await Assert.ThrowsAsync<RateUnavailableException>(() => source.GetUsdRateAsync(Ct));
    }

    [Fact]
    public async Task A_dead_check_leaves_the_rate_recorded_as_unchecked()
    {
        using var source = Source(new Exchanges { Kraken = _kraken, Coinbase = null });

        var rate = await source.GetUsdRateAsync(Ct);

        Assert.Equal("kraken", rate.Source);
        Assert.Equal("100000.10000", rate.Rate);
    }

    [Fact]
    public async Task A_rate_is_reused_for_a_short_while_then_fetched_again()
    {
        var http = new Exchanges { Kraken = _kraken, Coinbase = _coinbase };
        var clock = new Clock();
        using var source = Source(http, clock);

        var first = await source.GetUsdRateAsync(Ct);
        var second = await source.GetUsdRateAsync(Ct);
        clock.Advance(TimeSpan.FromSeconds(31));
        var third = await source.GetUsdRateAsync(Ct);

        Assert.Same(first, second);
        Assert.NotSame(first, third);
        Assert.Equal(4, http.Requested.Count);
    }

    [Fact]
    public async Task Coinbase_can_be_the_primary()
    {
        using var source = Source(new Exchanges { Kraken = _kraken, Coinbase = _coinbase }, options: new RateOptions { Primary = RateOptions.Coinbase, Check = RateOptions.Kraken });

        var rate = await source.GetUsdRateAsync(Ct);

        Assert.Equal("100050.00", rate.Rate);
        Assert.Equal("coinbase (checked: kraken)", rate.Source);
    }

    [Theory]
    [InlineData("bitstamp", "coinbase", "Primary")]
    [InlineData("kraken", "kraken", "Check")]
    [InlineData("kraken", "", null)]
    public void Options_name_known_exchanges(string primary, string check, string? failure)
    {
        var result = new RateOptionsValidator().Validate(null, new RateOptions { Primary = primary, Check = check });

        if (failure is null)
        {
            Assert.True(result.Succeeded, result.FailureMessage);
        }
        else
        {
            Assert.Contains(failure, result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Options_refuse_plain_http_exchanges()
    {
        var result = new RateOptionsValidator().Validate(null, new RateOptions { KrakenBaseUrl = new Uri("http://api.kraken.com") });

        Assert.Contains("https", result.FailureMessage, StringComparison.Ordinal);
    }

    private static ExchangeRateSource Source(Exchanges http, TimeProvider? clock = null, RateOptions? options = null) =>
        new(new Factory(http), new Monitor(options ?? new RateOptions()), clock ?? TimeProvider.System, NullLogger<ExchangeRateSource>.Instance);

    private sealed class Exchanges : HttpMessageHandler
    {
        public string? Kraken { get; init; }

        public string? Coinbase { get; init; }

        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (Requested)
            {
                Requested.Add(path);
            }

            var body = request.RequestUri.Host == "api.kraken.com" ? Kraken : Coinbase;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Monitor(RateOptions value) : IOptionsMonitor<RateOptions>
    {
        public RateOptions CurrentValue => value;

        public RateOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<RateOptions, string?> listener) => null;
    }

    private sealed class Clock : TimeProvider
    {
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }
}
