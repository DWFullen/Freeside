using Freeside.Core.Bitcoin;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Security;

/// <summary>
/// The app's cookies are all <c>__Host-</c> and Secure, and antiforgery refuses to issue a Secure
/// cookie on a request it sees as plain HTTP. Two cases make a request count as HTTPS:
/// behind the TLS-terminating ingress, via X-Forwarded-Proto when <c>Http:TrustForwardedHeaders</c>
/// is on; and on regtest only, http://localhost, which browsers treat as a secure context and on
/// which they accept Secure cookies.
/// Trusting forwarded headers needs <c>Http:FrontDoorId</c> too: without the Front Door check
/// (<see cref="FrontDoorGuard"/>) a client could reach the origin and set X-Forwarded-For itself.
/// </summary>
internal static class HttpsSetup
{
    public const string SectionName = "Http";

    public static IServiceCollection AddFreesideHttps(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            // Container Apps' ingress has no fixed address; the app is reachable only through it
            // (PR 8c). Hops to trust: Front Door, then the ingress.
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.ForwardLimit = section.GetValue("ForwardLimit", 2);
        });
        return services;
    }

    public static IApplicationBuilder UseFreesideHttps(this WebApplication app)
    {
        var section = app.Configuration.GetSection(SectionName);
        var frontDoorId = section["FrontDoorId"];
        var trustForwarded = section.GetValue("TrustForwardedHeaders", false);
        if (trustForwarded && string.IsNullOrWhiteSpace(frontDoorId))
        {
            throw new InvalidOperationException(
                "Http:TrustForwardedHeaders needs Http:FrontDoorId, the Front Door profile ID: without it a client could set X-Forwarded-For.");
        }

        if (!string.IsNullOrWhiteSpace(frontDoorId))
        {
            app.Use((context, next) =>
            {
                if (FrontDoorGuard.IsAllowed(context, frontDoorId))
                {
                    return next(context);
                }

                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            });
        }

        if (trustForwarded)
        {
            app.UseForwardedHeaders();
        }

        var network = app.Services.GetRequiredService<IOptions<BitcoinOptions>>();
        return app.Use((context, next) =>
        {
            if (!context.Request.IsHttps
                && string.Equals(context.Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                && BitcoinNetworkParser.TryParse(network.Value.Network, out var parsed)
                && parsed == BitcoinNetwork.Regtest)
            {
                context.Request.Scheme = Uri.UriSchemeHttps;
            }

            return next(context);
        });
    }
}
