using Freeside.Core.Fakes;
using Freeside.Core.Monetary;

namespace Freeside.Core.Payments.Fakes;

/// <summary>
/// Stands in for the rate source until #90 picks one: a fixed BTC/USD rate, recorded as
/// <see cref="Source"/> on every order. Regtest only. A test can change the rate or make it fail.
/// </summary>
public sealed class FakeRateSource(TimeProvider time) : IRateSource, IFakeService
{
    public const string Source = "fake-regtest";

    private volatile string? _rate = "100000";

    /// <summary>USD per bitcoin, or null to fail as a dead source would.</summary>
    public string? Rate
    {
        get => _rate;
        set => _rate = value;
    }

    public Task<ExchangeRate> GetUsdRateAsync(CancellationToken cancellationToken = default) =>
        _rate is { } rate
            ? Task.FromResult(new ExchangeRate(rate, Currency.Usd, Source, time.GetUtcNow()))
            : throw new RateUnavailableException("The fake rate source is set to fail.");
}
