using Freeside.Infrastructure.Catalog;

namespace Freeside.Web.Catalog;

/// <summary>
/// A storefront's accent colour as a stylesheet (#69). The CSP allows styles from this site only and
/// no inline styles, so branding comes from here. The colour is validated as <c>#rrggbb</c>.
/// </summary>
internal static class StorefrontThemeEndpoint
{
    public static IEndpointRouteBuilder MapStorefrontThemes(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/{developer}/theme.css", async (string developer, Storefronts storefronts, HttpContext context) =>
        {
            var accent = await storefronts.AccentAsync(developer, context.RequestAborted);
            context.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Text(accent is null ? "" : $":root {{ --accent: {accent}; }}\n", "text/css; charset=utf-8");
        });
        return endpoints;
    }
}
