using Freeside.Infrastructure.Uploads;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Library;

/// <summary>
/// <c>PUT /uploads/fake/{token}?comp=block&amp;blockid=</c>: the regtest fake quarantine's write
/// grant, accepting Azure's Put Block and nothing else (#104). Mapped only when that store is
/// registered, which the fake guard allows only on regtest.
/// </summary>
internal static class FakeQuarantineEndpoint
{
    public static IEndpointRouteBuilder MapFakeQuarantine(this IEndpointRouteBuilder endpoints)
    {
        if (endpoints.ServiceProvider.GetService<FakeQuarantineStore>() is null)
        {
            return endpoints;
        }

        endpoints.MapPut(FakeQuarantineStore.PathPrefix + "{token}", async (string token, string? comp, string? blockid, FakeQuarantineStore store, IOptions<UploadOptions> options, HttpContext context) =>
        {
            if (store.Resolve(token) is not { } blob)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (comp != "block" || string.IsNullOrEmpty(blockid))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                await store.PutBlockAsync(blob, blockid, context.Request.Body, options.Value.BlockSize, context.RequestAborted);
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException)
            {
                return Results.BadRequest();
            }

            return Results.StatusCode(StatusCodes.Status201Created);
        }).DisableAntiforgery();
        return endpoints;
    }
}
