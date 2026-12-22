using Freeside.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Web.Library;

/// <summary>
/// The checksum and signed manifest published next to each build (#107, #108; AGENTS.md invariant
/// 13, ADR 0014): <c>/builds/{id}/SHA256SUMS</c> is a <c>sha256sum -c</c> file, and
/// <c>/builds/{id}/manifest.json</c> is the developer's signed Nostr event. Neither needs a login,
/// so anyone holding a copy of the build can check it; they say nothing a buyer's download
/// doesn't, and are immutable like the build.
/// </summary>
internal static class BuildManifestEndpoints
{
    public static IEndpointRouteBuilder MapBuildManifests(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/builds/{id:guid}/SHA256SUMS", async (Guid id, FreesideDbContext db, HttpContext context) =>
        {
            var build = await db.Builds.AsNoTracking().SingleOrDefaultAsync(b => b.Id == id, context.RequestAborted);
            if (build is null)
            {
                return Results.NotFound();
            }

            Immutable(context);
            return Results.Text(build.Sums, "text/plain; charset=utf-8");
        });
        endpoints.MapGet("/builds/{id:guid}/manifest.json", async (Guid id, FreesideDbContext db, HttpContext context) =>
        {
            var manifest = await db.Builds.AsNoTracking().Where(b => b.Id == id).Select(b => b.ManifestJson).SingleOrDefaultAsync(context.RequestAborted);
            if (manifest is null)
            {
                return Results.NotFound();
            }

            Immutable(context);
            return Results.Text(manifest, "application/json; charset=utf-8");
        });
        return endpoints;
    }

    private static void Immutable(HttpContext context)
    {
        context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        context.Response.Headers.ContentDisposition = "inline";
    }
}
