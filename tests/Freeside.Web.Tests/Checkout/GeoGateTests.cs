using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Geo;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Freeside.Web.Tests.Checkout;

/// <summary>
/// The US-only gate (#97; project.md P5): an address outside the US is refused, an unknown one
/// goes by the declaration, and the evidence (never the address) is kept on the order.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class GeoGateTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress _buyer = IPAddress.Parse("203.0.113.7");

    private static readonly Dictionary<string, string?> _fakes = new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
        ["Payments:PayoutPlanAdapter"] = "Fake",
        ["Geo:Adapter"] = "Fake",
    };

    [Fact]
    public async Task An_address_outside_the_US_is_refused_with_no_order()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes) { RemoteAddress = _buyer };
        factory.Services.GetRequiredService<FakeGeoLocator>().Set(_buyer, "DE");
        using var client = factory.CreateClient();

        using var started = await StartAsync(client, title, "TX", "78701");
        var html = WebUtility.HtmlDecode(await started.Content.ReadAsStringAsync(Ct));

        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Contains("only to buyers in the US", html, StringComparison.Ordinal);
        Assert.Equal(0L, await CountAsync(title.DeveloperId));
    }

    [Fact]
    public async Task A_US_address_in_another_state_is_accepted_and_recorded_without_the_address()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes) { RemoteAddress = _buyer };
        factory.Services.GetRequiredService<FakeGeoLocator>().Set(_buyer, "US", "CA");
        using var client = factory.CreateClient();

        using var started = await StartAsync(client, title, "TX", "78701");

        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        Assert.Equal("US|CA|fake|TX", await GeoAsync(title.DeveloperId));
    }

    [Fact]
    public async Task An_unknown_address_goes_by_the_declaration()
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(1_500));
        await using var factory = new AuthWebFactory(services, _fakes) { RemoteAddress = _buyer };
        using var client = factory.CreateClient();

        using var started = await StartAsync(client, title, "TX", "78701");

        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        Assert.Equal("||fake|TX", await GeoAsync(title.DeveloperId));
    }

    private async Task<long> CountAsync(Guid developerId)
    {
        await using var connection = new NpgsqlConnection(services.AppConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM orders WHERE developer_id = @d", connection);
        command.Parameters.AddWithValue("d", developerId);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<string> GeoAsync(Guid developerId)
    {
        await using var connection = new NpgsqlConnection(services.AppConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT concat_ws('|', coalesce(geo_country, ''), coalesce(geo_region, ''), geo_source, buyer_us_state) FROM orders WHERE developer_id = @d", connection);
        command.Parameters.AddWithValue("d", developerId);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient client, CheckoutSeed.SeededTitle title, string state, string zip)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UsState"] = state,
            ["Zip"] = zip,
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(title.StartPage, form, Ct);
    }
}
