using Freeside.Web.Security;
using Microsoft.AspNetCore.Http;

namespace Freeside.Web.Tests.Security;

public sealed class FrontDoorGuardTests
{
    private const string _id = "6d0f2a4e-1c3b-4b8e-9f6a-2b7c8d9e0f11";

    [Fact]
    public void Allows_the_matching_profile_id()
    {
        Assert.True(FrontDoorGuard.IsAllowed(Request("/", _id), _id));
    }

    [Fact]
    public void Compares_ids_without_case()
    {
        Assert.True(FrontDoorGuard.IsAllowed(Request("/", _id.ToUpperInvariant()), _id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    public void Refuses_a_missing_or_other_profile_id(string? presented)
    {
        Assert.False(FrontDoorGuard.IsAllowed(Request("/library", presented), _id));
    }

    [Fact]
    public void Refuses_two_id_headers()
    {
        var context = Request("/", _id);
        context.Request.Headers.Append(FrontDoorGuard.HeaderName, "other");

        Assert.False(FrontDoorGuard.IsAllowed(context, _id));
    }

    [Fact]
    public void Lets_health_probes_through_without_the_header()
    {
        Assert.True(FrontDoorGuard.IsAllowed(Request("/healthz", null), _id));
    }

    private static DefaultHttpContext Request(string path, string? frontDoorId)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (frontDoorId is not null)
        {
            context.Request.Headers[FrontDoorGuard.HeaderName] = frontDoorId;
        }

        return context;
    }
}
