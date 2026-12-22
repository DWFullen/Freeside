using Freeside.Core.Orders;

namespace Freeside.Core.Tests.Orders;

public sealed class GeoRuleTests
{
    [Theory]
    [InlineData(null, null, GeoDecision.Accept)]
    [InlineData("US", null, GeoDecision.Accept)]
    [InlineData("US", "TX", GeoDecision.Accept)]
    [InlineData("US", "CA", GeoDecision.AcceptStateDiffers)]
    [InlineData("DE", null, GeoDecision.Refuse)]
    [InlineData("CA", "ON", GeoDecision.Refuse)]
    public void Only_an_address_outside_the_US_refuses(string? country, string? region, GeoDecision expected) =>
        Assert.Equal(expected, GeoRule.Decide("tx", new GeoEvidence("test", country, region)));
}
