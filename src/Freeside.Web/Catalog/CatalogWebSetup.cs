using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Catalog;

/// <summary>Catalog pages' services: the age gate and the search rate limit (#72, #73).</summary>
internal static class CatalogWebSetup
{
    public const string SearchRateLimitPolicy = "search";

    /// <summary>Searches per client IP per minute. Browsing pages isn't limited; search does real work per request.</summary>
    public const int SearchesPerMinute = 30;

    public static IServiceCollection AddFreesideCatalogWeb(this IServiceCollection services)
    {
        services.AddScoped<AgeGate>();
        services.Configure<RateLimiterOptions>(options => options.AddPolicy(SearchRateLimitPolicy, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = SearchesPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
        return services;
    }
}
