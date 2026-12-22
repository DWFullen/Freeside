using System.Collections.Concurrent;
using System.Net;
using Freeside.Core.Orders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Freeside.Infrastructure.Geo;

/// <summary>
/// IP geolocation for the US-only rule (#97; project.md P5). The provider is decision #21,
/// PLACEHOLDER(geoip); until then <see cref="NoGeoLocator"/> reports unknown and checkout goes by
/// the buyer's declaration. Implementations get the address only to look it up and never keep it.
/// </summary>
public interface IGeoLocator
{
    Task<GeoEvidence> LocateAsync(IPAddress? address, CancellationToken cancellationToken = default);
}

/// <summary>No provider configured: every address is unknown.</summary>
public sealed class NoGeoLocator : IGeoLocator
{
    public const string Source = "none";

    public Task<GeoEvidence> LocateAsync(IPAddress? address, CancellationToken cancellationToken = default) =>
        Task.FromResult(GeoEvidence.Unknown(Source));
}

/// <summary>Regtest and test stand-in: answers from a table; anything else is unknown.</summary>
public sealed class FakeGeoLocator : IGeoLocator, Core.Fakes.IFakeService
{
    public const string Source = "fake";

    private readonly ConcurrentDictionary<IPAddress, (string Country, string? Region)> _table = new();

    public void Set(IPAddress address, string country, string? region = null) => _table[address] = (country, region);

    public Task<GeoEvidence> LocateAsync(IPAddress? address, CancellationToken cancellationToken = default) =>
        Task.FromResult(address is not null && _table.TryGetValue(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, out var hit)
            ? new GeoEvidence(Source, hit.Country, hit.Region)
            : GeoEvidence.Unknown(Source));
}

public static class GeoServiceCollectionExtensions
{
    public const string AdapterKey = "Geo:Adapter";

    /// <summary><c>Geo:Adapter</c>: <c>Fake</c> on regtest; otherwise none until #21 picks a provider.</summary>
    public static IServiceCollection AddFreesideGeo(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration[AdapterKey] == "Fake")
        {
            Core.Fakes.FakeServiceCollectionExtensions.AddFake<IGeoLocator, FakeGeoLocator>(services);
            services.AddSingleton(provider => (FakeGeoLocator)provider.GetRequiredService<IGeoLocator>());
        }
        else
        {
            services.TryAddSingleton<IGeoLocator, NoGeoLocator>();
        }

        return services;
    }
}
