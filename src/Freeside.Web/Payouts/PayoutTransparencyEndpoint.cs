using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using Freeside.Infrastructure.Payouts.Signed;

namespace Freeside.Web.Payouts;

/// <summary>
/// <c>GET /.well-known/freeside/payout-configs/{developerId}</c> (payments.md §7.2): the public
/// binding, the active and pending commitment events, and the chain of event IDs, for
/// <c>freeside-watch</c> and anyone else. Never a payload. Cached for 60 s.
/// </summary>
internal static class PayoutTransparencyEndpoint
{
    public static IEndpointRouteBuilder MapPayoutTransparency(this IEndpointRouteBuilder endpoints)
    {
        if (endpoints.ServiceProvider.GetService<Nip05Resolver>() is null)
        {
            return endpoints;
        }

        endpoints.MapGet("/.well-known/freeside/payout-configs/{developerId:guid}", async (Guid developerId, [FromServices] PayoutConfigs configs, HttpContext context) =>
        {
            var view = await configs.TransparencyAsync(developerId, context.RequestAborted);
            if (view.PubKey is null && view.Chain.Count == 0)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "public, max-age=60";
            return Results.Json(new
            {
                developer = developerId,
                binding = view.PubKey is null ? null : new { nip05 = view.Nip05, pubkey = view.PubKey, since = view.BindingSince },
                active = Parse(view.ActiveEventJson),
                pending = Parse(view.PendingEventJson),
                chain = view.Chain,
                frozen = view.Frozen,
            });
        });
        return endpoints;
    }

    private static JsonElement? Parse(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
