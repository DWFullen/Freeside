using System.Net;
using System.Security.Cryptography;
using BTCPayServer.Client.Models;
using Freeside.Core.Bitcoin;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Payments;
using Freeside.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NBitcoin;
using NBitcoin.RPC;
using Npgsql;

namespace Freeside.Regtest.Tests;

/// <summary>
/// The BTCPay rail against the real regtest stack (docs/plans/phase-0.md, PR 6b): a real webhook
/// through the Web host and the inbox to the Worker, and the SOCKS proxy path that stands in for Tor.
/// </summary>
[Trait("Category", "Regtest")]
public sealed class BtcpayRailRegtestTests(RegtestStoreFixture stack) : IClassFixture<RegtestStoreFixture>
{
    private static readonly TimeSpan _stateTimeout = TimeSpan.FromSeconds(90);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_paid_invoice_reaches_Paid_through_a_real_webhook_the_inbox_and_a_refetch()
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var port = WebhookListener.FreePort();
        var settings = Settings(RegtestStack.BtcpayUrl.ToString(), proxy: null, secret);

        await using var web = new KestrelWebFactory(settings, port);
        web.StartServer();
        using var worker = BuildWorker(settings);
        await worker.StartAsync(Ct);

        // The startup check verified the store's network, so the rail isn't held.
        Assert.Null(web.Services.GetRequiredService<RailHealth>().HeldBecause(RailId.BtcpayOnchain));

        await stack.Btcpay.CreateWebhook(
            stack.StoreId,
            new CreateStoreWebhookRequest
            {
                Url = $"http://host.docker.internal:{port}/webhooks/btcpay/{stack.StoreId}",
                Secret = secret,
                Enabled = true,
                AutomaticRedelivery = true,
                AuthorizedEvents = new StoreWebhookBaseData.AuthorizedEventsData { Everything = true },
            },
            Ct);

        RailInvoice invoice;
        using (var scope = web.Services.CreateScope())
        {
            var rail = scope.ServiceProvider.GetServices<IPaymentRail>().Single(r => r.Id == RailId.BtcpayOnchain);
            invoice = await scope.ServiceProvider.GetRequiredService<PaymentService>()
                .CreateAsync(new RailRoute(rail, stack.StoreId), "order-e2e", new MilliSats(100_000_000), "corr-" + Guid.NewGuid().ToString("N"), Ct);
        }

        Assert.StartsWith("bcrt1", invoice.Destination, StringComparison.Ordinal);
        await stack.Bitcoind.SendToAddressAsync(
            BitcoinAddress.Create(invoice.Destination, NBitcoin.Network.RegTest),
            NBitcoin.Money.Satoshis(invoice.Amount.Value / MilliSats.PerSat),
            new SendToAddressParameters { Replaceable = false },
            Ct);
        await WaitForStateAsync(invoice.Ref, "Confirming");

        await stack.Bitcoind.GenerateAsync(1, Ct);
        await WaitForStateAsync(invoice.Ref, "Paid");
        await worker.StopAsync(Ct);

        Assert.Equal(
            ["payment.created: -> AwaitingPayment", "payment.state: AwaitingPayment -> Confirming", "payment.state: Confirming -> Paid"],
            await LedgerAsync(invoice.Ref));
        Assert.False(await ScalarAsync<bool>("SELECT needs_review FROM rail_invoices WHERE external_id = @id", invoice.Ref.ExternalId));
    }

    [Fact]
    public async Task The_rail_cancels_an_invoice_with_only_its_minimal_permissions()
    {
        using var host = BuildRailHost(Settings(RegtestStack.BtcpayUrl.ToString(), proxy: null, "unused-webhook-secret-0001"));
        await host.StartAsync(Ct);
        var rail = host.Services.GetServices<IPaymentRail>().Single(r => r.Id == RailId.BtcpayOnchain);
        var invoice = await rail.CreateAsync(new PaymentRequestSpec(stack.StoreId, "order-cancel", new MilliSats(50_000_000), "corr-cancel"), Ct);

        await rail.CancelAsync(invoice.Ref, Ct);

        var snapshot = await rail.GetAsync(invoice.Ref, Ct);
        Assert.Equal((RailInvoiceState.Invalid, true), (snapshot.State, snapshot.Has(RailInvoiceConditions.ManuallyMarked)));
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task The_rail_reaches_BTCPay_through_the_SOCKS_proxy_which_resolves_the_name()
    {
        using var host = BuildRailHost(Settings(RegtestStack.BtcpayUrlBehindProxy, RegtestStack.SocksProxy, "unused-webhook-secret-0001"));
        await host.StartAsync(Ct);
        Assert.Null(host.Services.GetRequiredService<RailHealth>().HeldBecause(RailId.BtcpayOnchain));
        var rail = host.Services.GetServices<IPaymentRail>().Single(r => r.Id == RailId.BtcpayOnchain);

        var invoice = await rail.CreateAsync(new PaymentRequestSpec(stack.StoreId, "order-proxy", new MilliSats(50_000_000), "corr-proxy"), Ct);
        var snapshot = await rail.GetAsync(invoice.Ref, Ct);

        Assert.StartsWith("bcrt1", invoice.Destination, StringComparison.Ordinal);
        Assert.Equal(RailInvoiceState.New, snapshot.State);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Without_the_proxy_the_compose_name_does_not_resolve()
    {
        using var host = BuildRailHost(Settings(RegtestStack.BtcpayUrlBehindProxy, proxy: null, "unused-webhook-secret-0001"));
        await host.StartAsync(Ct);
        var rail = host.Services.GetServices<IPaymentRail>().Single(r => r.Id == RailId.BtcpayOnchain);

        var ex = await Assert.ThrowsAsync<RailUnavailableException>(() =>
            rail.CreateAsync(new PaymentRequestSpec(stack.StoreId, "order-proxy", new MilliSats(50_000_000), "corr-proxy"), Ct));

        Assert.Equal(RailFailureKind.Transient, ex.Kind);
        Assert.Equal("network-unverified", host.Services.GetRequiredService<RailHealth>().HeldBecause(RailId.BtcpayOnchain));
        await host.StopAsync(Ct);
    }

    private Dictionary<string, string?> Settings(string baseUrl, string? proxy, string secret) => new()
    {
        ["Bitcoin:Network"] = "regtest",
        ["Database:ConnectionString"] = RegtestStack.AppDatabase,
        ["Database:Authentication"] = "Password",
        ["Auth:PublicOrigin"] = "http://localhost:5080",
        ["Auth:Passkeys:ServerDomain"] = "localhost",
        ["Email:From"] = "Freeside <no-reply@freeside.localhost>",
        ["Email:Smtp:Host"] = "127.0.0.1",
        ["Email:Smtp:Port"] = "1025",
        ["Email:Smtp:UseTls"] = "false",
        ["Btcpay:BaseUrl"] = baseUrl,
        ["Btcpay:ApiKey"] = stack.RailApiKey,
        ["Btcpay:SocksProxy"] = proxy,
        ["Btcpay:StartupCheckTimeout"] = "00:00:10",
        ["Btcpay:Stores:0:StoreId"] = stack.StoreId,
        ["Btcpay:Stores:0:WebhookSecret"] = secret,
        ["WorkQueues:PollInterval"] = "00:00:00.200",
    };

    private static IHost BuildWorker(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        WorkerServices.Configure(builder.Services, builder.Configuration);
        return builder.Build();
    }

    private static IHost BuildRailHost(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddBitcoinNetwork();
        builder.Services.AddFreesidePayments(builder.Configuration);
        builder.Services.AddFreesidePaymentRails();
        return builder.Build();
    }

    private static async Task WaitForStateAsync(RailInvoiceRef invoice, string state)
    {
        var deadline = DateTimeOffset.UtcNow + _stateTimeout;
        string? current = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            current = await ScalarAsync<string>("SELECT state FROM rail_invoices WHERE external_id = @id", invoice.ExternalId);
            if (current == state)
            {
                return;
            }

            await Task.Delay(250, Ct);
        }

        Assert.Fail($"Invoice {invoice.ExternalId} is {current} after {_stateTimeout.TotalSeconds:0}s; expected {state}.");
    }

    private static async Task<List<string>> LedgerAsync(RailInvoiceRef invoice)
    {
        await using var connection = new NpgsqlConnection(RegtestStack.AppDatabase);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT entry_type || ': ' || coalesce(previous_state || ' ', '') || '-> ' || next_state
            FROM ledger_entries WHERE subject_type = 'rail-invoice' AND subject_id = @subject ORDER BY id
            """, connection);
        command.Parameters.AddWithValue("subject", $"{invoice.Rail}:{invoice.ExternalId}");
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task<T> ScalarAsync<T>(string sql, string id)
    {
        await using var connection = new NpgsqlConnection(RegtestStack.AppDatabase);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>The real Web host, on Kestrel on every interface, so BTCPay's container can reach it.</summary>
    private sealed class KestrelWebFactory : WebApplicationFactory<Program>
    {
        private readonly Dictionary<string, string?> _settings;

        public KestrelWebFactory(Dictionary<string, string?> settings, int port)
        {
            _settings = settings;
            UseKestrel(kestrel => kestrel.Listen(IPAddress.Any, port));
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(_settings));
    }
}
