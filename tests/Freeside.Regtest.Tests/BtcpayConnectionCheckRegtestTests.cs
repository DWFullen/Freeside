using BTCPayServer.Client.Models;
using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payments.Btcpay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Regtest.Tests;

/// <summary>The read-only BTCPay connection check (#38) against the regtest stack.</summary>
[Trait("Category", "Regtest")]
public sealed class BtcpayConnectionCheckRegtestTests(RegtestStoreFixture stack) : IClassFixture<RegtestStoreFixture>
{
    [Fact]
    public async Task Passes_against_the_regtest_stack_including_a_test_webhook_to_the_app()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var listener = await WebhookListener.StartAsync();
        await stack.Btcpay.CreateWebhook(
            stack.StoreId,
            new CreateStoreWebhookRequest
            {
                Url = listener.UrlForBtcpay(BtcpayWebhook.RoutePathFor(stack.StoreId).TrimStart('/')),
                Secret = "connection-check",
                Enabled = true,
                AutomaticRedelivery = false,
                AuthorizedEvents = new StoreWebhookBaseData.AuthorizedEventsData { Everything = true },
            },
            ct);
        await stack.Btcpay.CreateInvoice(stack.StoreId, new CreateInvoiceRequest { Amount = 0.001m, Currency = "BTC" }, ct);
        await WaitForDeliveryAsync(listener, ct);

        var (code, output) = await RunAsync(stack.RailApiKey, stack.ProvisioningApiKey, ct);

        Assert.True(code == 0, output);
        Assert.Contains("ok    synchronized", output, StringComparison.Ordinal);
        Assert.Contains($"ok    server version: {BtcpayConnectionCheck.ExpectedServerVersion}", output, StringComparison.Ordinal);
        Assert.Contains("redelivery was acknowledged", output, StringComparison.Ordinal);
        Assert.Contains("addresses start bcrt1", output, StringComparison.Ordinal);
        Assert.Contains("round trips: 5 health calls", output, StringComparison.Ordinal);
        Assert.DoesNotContain(RegtestStack.BtcpayUrl.Host + ":" + RegtestStack.BtcpayUrl.Port, output, StringComparison.Ordinal);
        Assert.True(listener.Received.Count >= 2, "the redelivery reached the listener");
    }

    private static async Task WaitForDeliveryAsync(WebhookListener listener, CancellationToken ct)
    {
        for (var i = 0; i < 60 && listener.Received.IsEmpty; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }

        Assert.False(listener.Received.IsEmpty, "BTCPay delivered no webhook for the new invoice");
    }

    [Fact]
    public async Task Skips_the_webhook_without_the_provisioning_key()
    {
        var (code, output) = await RunAsync(stack.RailApiKey, provisioningKey: null, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        Assert.Contains("skip ", output, StringComparison.Ordinal);
        Assert.Contains("needs Btcpay:ProvisioningApiKey to redeliver", output, StringComparison.Ordinal);
    }

    private async Task<(int Code, string Output)> RunAsync(string apiKey, string? provisioningKey, CancellationToken ct)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bitcoin:Network"] = "regtest",
                ["Btcpay:BaseUrl"] = RegtestStack.BtcpayUrl.ToString(),
                ["Btcpay:ApiKey"] = apiKey,
                ["Btcpay:ProvisioningApiKey"] = provisioningKey,
                ["Btcpay:Stores:0:StoreId"] = stack.StoreId,
                ["Btcpay:Stores:0:WebhookSecret"] = "connection-check",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddBitcoinNetwork();
        services.AddBtcpayConnectionCheck();
        await using var provider = services.BuildServiceProvider();

        using var output = new StringWriter();
        var code = await provider.GetRequiredService<BtcpayConnectionCheck>().RunAsync(output, ct);
        return (code, output.ToString());
    }
}
