using Freeside.Infrastructure;
using Freeside.Infrastructure.Library;
using Freeside.Infrastructure.Receipts;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Web.Library;

/// <summary>
/// <c>/.well-known/freeside-receipt-keys.json</c> (#102, ADR 0015): every key that has signed a
/// receipt, as a JWK Set (RFC 7517). Keys are only ever added, so a receipt signed before a
/// rotation still verifies. Buyers' library exports carry the same set.
/// </summary>
internal static class ReceiptKeyEndpoints
{
    public const string Path = "/.well-known/freeside-receipt-keys.json";

    public static IEndpointRouteBuilder MapReceiptKeys(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, async (FreesideDbContext db, HttpContext context) =>
        {
            var keys = await db.Set<ReceiptKeyRecord>().AsNoTracking().OrderBy(k => k.FirstUsedAt).ToListAsync(context.RequestAborted);
            context.Response.Headers.CacheControl = "public, max-age=3600";
            context.Response.Headers.AccessControlAllowOrigin = "*";
            return Results.Json(new { keys = keys.Select(ReceiptKeys.Jwk) });
        });
        return endpoints;
    }
}
