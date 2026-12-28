using Azure.Core;
using Freeside.Infrastructure.Database;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Freeside.Worker.Tests;

public sealed class StartupTests
{
    // Nothing listens on port 1: the worker must start without connecting. With no handlers
    // registered yet, the queue processors don't poll.
    private const string _passwordConnection = "Host=127.0.0.1;Port=1;Database=freeside;Username=freeside_app_login;Password=unused";
    private const string _entraConnection = "Host=127.0.0.1;Port=1;Database=freeside;Username=freeside-worker;SSL Mode=Require";

    [Theory]
    [InlineData("regtest")]
    [InlineData("signet")]
    public async Task Worker_starts_and_stops_when_the_network_is_valid(string network)
    {
        using var host = BuildHost(network, withDatabase: true);

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void The_refund_pass_can_resolve_what_it_runs()
    {
        using var host = BuildHost("regtest", withDatabase: true);
        using var scope = host.Services.CreateScope();

        // The hourly pass resolves these in its own scope (#118, #119); a missing registration only shows at run time.
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Freeside.Infrastructure.Refunds.RefundExecution>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Freeside.Infrastructure.Refunds.RefundSla>());
    }

    [Fact]
    public void With_signed_payouts_the_worker_sends_payout_change_notices()
    {
        using var host = BuildHost("regtest", withDatabase: true, new Dictionary<string, string?>
        {
            ["Payouts:Signed:Host"] = "freesidegames.example",
            ["Payouts:Signed:RelayAdapter"] = "Fake",
        });
        using var scope = host.Services.CreateScope();

        var handlers = scope.ServiceProvider.GetServices<Freeside.Core.Messaging.IOutboxHandler>();
        Assert.Contains(handlers, h => h.MessageType == Freeside.Infrastructure.Payouts.Signed.PayoutConfigs.ChangePendingMessageType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("testnet3")]
    [InlineData("Mainnet")]
    [InlineData("1")]
    public async Task Worker_refuses_to_start_when_the_network_is_missing_or_invalid(string? network)
    {
        using var host = BuildHost(network, withDatabase: true);

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(
            () => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Bitcoin:Network", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_refuses_to_start_without_database_configuration()
    {
        using var host = BuildHost("regtest", withDatabase: false);

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(
            () => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Database:ConnectionString", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("signet", "DataProtection:KeyVaultKeyId", null, "DataProtection:KeyVaultKeyId is required")]
    [InlineData("signet", "Email:Smtp:UseTls", "false", "Email:Smtp:UseTls must be true")]
    [InlineData("regtest", "Email:Smtp:Host", null, "Email:Smtp:Host is required")]
    [InlineData("regtest", "Email:From", "not an address", "Email:From is required")]
    [InlineData("signet", "Email:Adapter", "Acs", "Email:Acs:Endpoint is required")]
    public async Task Worker_refuses_to_start_with_unsafe_email_or_key_settings(string network, string key, string? value, string message)
    {
        using var host = BuildHost(network, withDatabase: true, new() { [key] = value });

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(
            () => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "SmtpEmailSender")]
    [InlineData("Smtp", "SmtpEmailSender")]
    [InlineData("Acs", "AcsEmailSender")]
    public void Email_adapter_setting_picks_the_sender(string? adapter, string expected)
    {
        using var host = BuildHost("signet", withDatabase: true, new()
        {
            ["Email:Adapter"] = adapter,
            ["Email:Acs:Endpoint"] = "https://acs-freeside-dev.unitedstates.communication.azure.com/",
        });

        var sender = host.Services.GetRequiredService<Freeside.Core.Email.IEmailSender>();

        Assert.Equal(expected, sender.GetType().Name);
    }

    // Same defaults as Program. The in-memory source is added last, so it overrides any ambient
    // Bitcoin__Network or Database__* environment variable (null values included). Signet uses
    // Entra, with a stand-in credential so nothing calls the managed identity endpoint.
    private static IHost BuildHost(string? network, bool withDatabase, Dictionary<string, string?>? overrides = null)
    {
        var entra = network is not (null or "regtest");
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = network,
            ["Database:ConnectionString"] = withDatabase ? (entra ? _entraConnection : _passwordConnection) : null,
            ["Database:Authentication"] = withDatabase ? (entra ? "EntraManagedIdentity" : "Password") : null,
            ["DataProtection:KeyVaultKeyId"] = entra ? "https://unused.vault.azure.net/keys/data-protection" : null,
            ["Email:From"] = "Freeside <no-reply@freeside.test>",
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = "1",
            ["Email:Smtp:UseTls"] = entra ? "true" : "false",
        });
        builder.Configuration.AddInMemoryCollection(overrides ?? []);
        builder.Services.AddKeyedSingleton<TokenCredential>(DatabaseServiceCollectionExtensions.TokenCredentialKey, new NoTokenCredential());
        WorkerServices.Configure(builder.Services, builder.Configuration);
        return builder.Build();
    }

    private sealed class NoTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The worker must not connect to the database at startup.");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The worker must not connect to the database at startup.");
    }
}
