using System.Security.Claims;
using Freeside.Core.Artifacts;
using Freeside.Core.Media;
using Freeside.Infrastructure.Media;
using Microsoft.Net.Http.Headers;

namespace Freeside.Web.Catalog;

/// <summary>
/// <c>GET /media/{sha256}.webp</c>: published title media (#205), served from this site's own origin
/// so pages need no third-party image host and the CSP stays <c>img-src 'self'</c> (AGENTS.md §4.10).
/// The bytes come from the artifact store with the web tier's read-only credentials. Content
/// addresses never change, so a public image is cacheable forever; a mature title's image is
/// cached only by the viewer's browser, and a draft's only shown to its developer, never cached.
/// </summary>
internal static class MediaEndpoint
{
    public static IEndpointRouteBuilder MapTitleMedia(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(MediaPaths.Prefix + "{name}", async (string name, HttpContext context, TitleMediaServing serving, AgeGate ageGate, IServiceProvider services) =>
        {
            if (!name.EndsWith(MediaPaths.Extension, StringComparison.Ordinal) || services.GetService<IArtifactStore>() is not { } store)
            {
                return Results.NotFound();
            }

            var sha = name[..^MediaPaths.Extension.Length];
            var account = context.User.Identity?.IsAuthenticated == true && Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
            var access = await serving.AccessAsync(sha, account, context.RequestAborted);
            if (access == MediaAccess.AgeGated && !await ageGate.IsAttestedAsync(context))
            {
                access = account is null ? null : await OwnerAsync(serving, sha, account.Value, context.RequestAborted);
            }

            if (access is null)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = access switch
            {
                MediaAccess.Public => "public, max-age=31536000, immutable",
                MediaAccess.AgeGated => "private, max-age=86400",
                _ => "private, no-store",
            };
            if (access != MediaAccess.Public)
            {
                context.Response.Headers.Vary = "Cookie";
            }

            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            var etag = new EntityTagHeaderValue($"\"{sha}\"");
            if (context.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Contains(etag.Tag.ToString(), StringComparison.Ordinal)))
            {
                context.Response.Headers.ETag = etag.ToString();
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            var content = await store.OpenReadAsync(sha, context.RequestAborted);
            return content is null
                ? Results.NotFound()
                : Results.Stream(content, TitleMedia.ContentType, entityTag: etag);
        });
        return endpoints;
    }

    // A mature title's developer sees its images without the gate, as a preview.
    private static async Task<MediaAccess?> OwnerAsync(TitleMediaServing serving, string sha, Guid account, CancellationToken cancellationToken) =>
        await serving.IsOwnerAsync(sha, account, cancellationToken) ? MediaAccess.OwnerOnly : null;
}
