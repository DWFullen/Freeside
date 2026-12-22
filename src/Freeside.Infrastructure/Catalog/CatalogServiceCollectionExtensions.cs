using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Infrastructure.Catalog;

public static class CatalogServiceCollectionExtensions
{
    /// <summary>The worker's daily adult-share measurement (#73).</summary>
    public static IServiceCollection AddFreesideCatalogMonitoring(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService<AdultShareMonitor>();
        return services;
    }
}
