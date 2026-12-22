using System.Diagnostics.Metrics;

namespace Freeside.Infrastructure.Observability;

/// <summary>
/// Counts requests turned away by a rate limit (#99; AGENTS.md §7.5), tagged with which limit.
/// ASP.NET Core also reports its own <c>aspnetcore.rate_limiting.requests</c>; this one adds the
/// limits enforced in services (per account) so one series covers all of them.
/// </summary>
public static class RateLimitMetrics
{
    public const string MeterName = "Freeside.RateLimits";
    public const string RejectedName = "freeside.rate_limit.rejected";

    private static readonly Meter _meter = new(MeterName);
    private static readonly Counter<long> _rejected = _meter.CreateCounter<long>(RejectedName, unit: "{request}", description: "Requests refused by a rate limit.");

    public static void Rejected(string limit) => _rejected.Add(1, new KeyValuePair<string, object?>("limit", limit));
}
