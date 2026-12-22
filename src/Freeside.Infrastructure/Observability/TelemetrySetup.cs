using Azure.Core;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Freeside.Infrastructure.Observability;

/// <summary>
/// OpenTelemetry metrics (#121; AGENTS.md §6.1, §7.5). Exported to Application Insights only when
/// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> is set, authenticated with the app's managed
/// identity (local auth is off on the component, decision on #10). Logs and traces are not
/// exported here: logs go through the redaction in #122 first.
/// </summary>
public static class TelemetrySetup
{
    public const string ConnectionStringKey = "APPLICATIONINSIGHTS_CONNECTION_STRING";

    /// <summary>
    /// Every meter the app exports. Built-in ASP.NET Core and runtime meters are listed by name;
    /// <c>System.Net.Http</c> is not, because its <c>server.address</c> tag would carry the BTCPay
    /// onion host (D21) and the hosts of developers' Lightning providers.
    /// </summary>
    public static readonly IReadOnlyList<string> Meters =
    [
        "Freeside.*",
        "Microsoft.AspNetCore.Hosting",
        "Microsoft.AspNetCore.Server.Kestrel",
        "Microsoft.AspNetCore.RateLimiting",
        "System.Runtime",
    ];

    /// <param name="serviceName">The role shown in Application Insights, such as <c>freeside-web</c>.</param>
    /// <param name="configure">Extra setup, for tests (an in-memory exporter).</param>
    public static IServiceCollection AddFreesideTelemetry(
        this IServiceCollection services, IConfiguration configuration, string serviceName, Action<MeterProviderBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = configuration[ConnectionStringKey];
        var export = !string.IsNullOrWhiteSpace(connectionString);
        if (!export && configure is null)
        {
            return services;
        }

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithMetrics(metrics =>
            {
                metrics.AddMeter([.. Meters]);
                if (export)
                {
                    // ManagedIdentityCredential, not DefaultAzureCredential: no fallback to developer sign-ins.
                    var clientId = configuration["AZURE_CLIENT_ID"];
                    TokenCredential credential = new ManagedIdentityCredential(string.IsNullOrWhiteSpace(clientId)
                        ? ManagedIdentityId.SystemAssigned
                        : ManagedIdentityId.FromUserAssignedClientId(clientId));
                    metrics.AddAzureMonitorMetricExporter(options =>
                    {
                        options.ConnectionString = connectionString;
                        options.Credential = credential;

                        // No disk buffer: the chiseled image has no writable temp folder, and a
                        // lost minute of metrics is better than retrying from disk.
                        options.DisableOfflineStorage = true;
                    });
                }

                configure?.Invoke(metrics);
            });
        return services;
    }
}
