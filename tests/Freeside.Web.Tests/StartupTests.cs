using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Tests;

public sealed class StartupTests
{
    [Theory]
    [InlineData("regtest")]
    [InlineData("signet")]
    public async Task Healthz_returns_200_when_the_network_is_valid(string network)
    {
        await using var factory = new WebFactory(network, withDatabase: true);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("testnet3")]
    [InlineData("Mainnet")]
    [InlineData("1")]
    public async Task Web_host_refuses_to_start_when_the_network_is_missing_or_invalid(string? network)
    {
        await using var factory = new WebFactory(network, withDatabase: true);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = FindInChain<OptionsValidationException>(ex);
        Assert.NotNull(validation);
        Assert.Contains("Bitcoin:Network", validation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Web_host_refuses_to_start_without_database_configuration()
    {
        await using var factory = new WebFactory("regtest", withDatabase: false);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = FindInChain<OptionsValidationException>(ex);
        Assert.NotNull(validation);
        Assert.Contains("Database:ConnectionString", validation.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("regtest", "Auth:PublicOrigin", null, "Auth:PublicOrigin is required")]
    [InlineData("regtest", "Auth:PublicOrigin", "https://localhost/account", "Auth:PublicOrigin is required")]
    [InlineData("regtest", "Auth:Passkeys:ServerDomain", null, "Auth:Passkeys:ServerDomain is required")]
    [InlineData("regtest", "Auth:Passkeys:ServerDomain", "example.test", "must be the host of Auth:PublicOrigin")]
    [InlineData("signet", "Auth:PublicOrigin", "http://freeside.test", "must be https and not localhost")]
    [InlineData("signet", "Auth:Passkeys:ServerDomain", "localhost", "must be the host of Auth:PublicOrigin")]
    [InlineData("signet", "DataProtection:KeyVaultKeyId", null, "DataProtection:KeyVaultKeyId is required")]
    [InlineData("signet", "DataProtection:KeyVaultKeyId", "http://unused.vault.azure.net/keys/k", "must be an https Key Vault key URL")]
    [InlineData("regtest", "Btcpay:ProvisioningApiKey", "a-provisioning-key", "must not be set on the web host")]
    public async Task Web_host_refuses_to_start_with_unsafe_auth_settings(string network, string key, string? value, string message)
    {
        await using var factory = new WebFactory(network, withDatabase: true, new() { [key] = value });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = FindInChain<OptionsValidationException>(ex);
        Assert.NotNull(validation);
        Assert.Contains(message, validation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_any_network_but_regtest_the_rp_id_cannot_be_localhost()
    {
        await using var factory = new WebFactory("signet", withDatabase: true, new()
        {
            ["Auth:PublicOrigin"] = "https://localhost",
            ["Auth:Passkeys:ServerDomain"] = "localhost",
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = FindInChain<OptionsValidationException>(ex);
        Assert.NotNull(validation);
        Assert.Contains("can't be localhost", validation.Message, StringComparison.Ordinal);
    }

    private static T? FindInChain<T>(Exception ex)
        where T : Exception => ex switch
        {
            T match => match,
            AggregateException aggregate => aggregate.InnerExceptions.Select(FindInChain<T>).FirstOrDefault(found => found is not null),
            { InnerException: { } inner } => FindInChain<T>(inner),
            _ => null,
        };

    // Sets Bitcoin:Network and Database explicitly (nulls included) so ambient Bitcoin__Network
    // or Database__* environment variables can't leak into these tests. Nothing listens on port 1:
    // the host must start, and serve /healthz, without connecting to the database.
    [Fact]
    public async Task Requests_without_the_Front_Door_id_get_403_once_it_is_configured()
    {
        await using var factory = new WebFactory("signet", withDatabase: true, new()
        {
            ["Http:TrustForwardedHeaders"] = "true",
            ["Http:FrontDoorId"] = "6d0f2a4e-1c3b-4b8e-9f6a-2b7c8d9e0f11",
        });
        using var client = factory.CreateClient();

        using var direct = await client.GetAsync(new Uri("/policies/refunds", UriKind.Relative), TestContext.Current.CancellationToken);
        using var probe = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, direct.StatusCode);
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
    }

    [Fact]
    public async Task Trusting_forwarded_headers_without_a_Front_Door_id_refuses_to_start()
    {
        await using var factory = new WebFactory("signet", withDatabase: true, new() { ["Http:TrustForwardedHeaders"] = "true" });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Http:FrontDoorId", FindInChain<InvalidOperationException>(ex)?.Message ?? ex.Message, StringComparison.Ordinal);
    }

    private sealed class WebFactory(string? network, bool withDatabase, Dictionary<string, string?>? overrides = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var entra = network is not (null or "regtest");
            var settings = new Dictionary<string, string?>
                {
                    ["Bitcoin:Network"] = network,
                    ["Database:ConnectionString"] = withDatabase
                        ? entra
                            ? "Host=127.0.0.1;Port=1;Database=freeside;Username=freeside-web;SSL Mode=Require"
                            : "Host=127.0.0.1;Port=1;Database=freeside;Username=freeside_app_login;Password=unused"
                        : null,
                    ["Database:Authentication"] = withDatabase ? (entra ? "EntraManagedIdentity" : "Password") : null,
                    ["DataProtection:KeyVaultKeyId"] = entra ? "https://unused.vault.azure.net/keys/data-protection" : null,
                    ["Auth:PublicOrigin"] = entra ? "https://freeside.test" : "https://localhost",
                    ["Auth:Passkeys:ServerDomain"] = entra ? "freeside.test" : "localhost",
                };
            foreach (var (key, value) in overrides ?? [])
            {
                settings[key] = value;
            }

            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings));
        }
    }
}
