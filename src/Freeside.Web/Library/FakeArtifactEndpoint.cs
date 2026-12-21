using Freeside.Infrastructure.Artifacts;

namespace Freeside.Web.Library;

/// <summary>
/// <c>GET /artifacts/fake/{token}</c>: serves the regtest fake store's files the way R2 serves a
/// presigned URL (#101), with Range support, as an attachment. Mapped only when that store is
/// registered, which the fake guard allows only on regtest.
/// </summary>
internal static class FakeArtifactEndpoint
{
    public static IEndpointRouteBuilder MapFakeArtifacts(this IEndpointRouteBuilder endpoints)
    {
        if (endpoints.ServiceProvider.GetService<FakeArtifactStore>() is null)
        {
            return endpoints;
        }

        endpoints.MapGet(FakeArtifactStore.PathPrefix + "{token}", (string token, FakeArtifactStore store, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return store.Resolve(token) is { } file
                ? Results.File(file.Path, "application/octet-stream", file.FileName, enableRangeProcessing: true)
                : Results.NotFound();
        });
        return endpoints;
    }
}
