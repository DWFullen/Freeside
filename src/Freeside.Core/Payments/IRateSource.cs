using Freeside.Core.Monetary;

namespace Freeside.Core.Payments;

/// <summary>
/// The BTC/USD rate checkout locks an order at (AGENTS.md §4.3). The source is a trust dependency:
/// it's recorded on every order, and when it fails checkout fails. There is never a silent
/// fallback to another source.
/// </summary>
public interface IRateSource
{
    /// <exception cref="RateUnavailableException">No fresh rate right now.</exception>
    Task<ExchangeRate> GetUsdRateAsync(CancellationToken cancellationToken = default);
}

/// <summary>Checkout can't lock a price right now.</summary>
public sealed class RateUnavailableException : Exception
{
    public RateUnavailableException()
        : base("No BTC/USD rate is available.")
    {
    }

    public RateUnavailableException(string message)
        : base(message)
    {
    }

    public RateUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A developer's payout rails for checkout (project.md §4.2). The real source reads the
/// developer's signed payout config and checks its NIP-05 pin before returning it (P4, #87);
/// null means the developer can't take payments, and checkout is refused with no failover.
/// </summary>
public interface IPayoutPlanSource
{
    Task<DeveloperRailPlan?> GetAsync(Guid developerId, CancellationToken cancellationToken = default);
}
