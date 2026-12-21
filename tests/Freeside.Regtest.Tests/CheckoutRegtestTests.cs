using System.Net;
using System.Security.Cryptography;
using BTCPayServer.Client.Models;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using NBitcoin;
using NBitcoin.RPC;
using Npgsql;

namespace Freeside.Regtest.Tests;

/// <summary>
/// A buyer checks out in a real browser and pays on regtest (#91): the page shows the store's
/// address in its QR, the payment goes through BTCPay's webhook, the inbox and the worker, and the
/// page turns to Paid on its own.
/// </summary>
[Trait("Category", "Regtest")]
public sealed class CheckoutRegtestTests(RegtestStoreFixture stack) : IClassFixture<RegtestStoreFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_guest_buys_a_title_in_the_browser_and_the_page_turns_to_paid()
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var port = WebhookListener.FreePort();
        var settings = Settings(secret);
        await using var web = new Web(settings, port);
        web.StartServer();
        using var worker = BuildWorker(settings);
        await worker.StartAsync(Ct);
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
        var (developerSlug, titleSlug) = await SeedAsync();

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = Environment.GetEnvironmentVariable("PLAYWRIGHT_CHROMIUM_EXECUTABLE") is { Length: > 0 } path ? path : null,
        });
        var page = await browser.NewPageAsync();
        var errors = new List<string>();
        page.Response += (_, response) =>
        {
            // Browsers ask for /favicon.ico on their own; the site has none yet.
            if (response.Status >= 400 && !response.Url.EndsWith("/favicon.ico", StringComparison.Ordinal))
            {
                errors.Add($"{response.Status} {response.Url}");
            }
        };
        page.PageError += (_, error) => errors.Add(error);

        await page.GotoAsync($"http://localhost:{port}/checkout/{developerSlug}/{titleSlug}");
        await page.FillAsync("#UsState", "TX");
        await page.FillAsync("#Zip", "78701");
        await page.ClickAsync("button[type=submit]");
        await page.WaitForURLAsync("**/checkout/pay");

        Assert.Equal($"http://localhost:{port}/checkout/pay", page.Url);
        Assert.Equal(1, await page.Locator("figure svg").CountAsync());
        var address = (await page.Locator("[data-testid=address]").TextContentAsync() ?? "").Trim();
        var link = await page.Locator("[data-testid=wallet-link]").GetAttributeAsync("href");
        Assert.StartsWith($"bitcoin:{address}?amount=", link, StringComparison.Ordinal);
        Assert.StartsWith("bcrt1", address, StringComparison.Ordinal);
        Assert.Contains("Waiting for payment.", await page.Locator("[data-testid=status]").InnerTextAsync(), StringComparison.Ordinal);

        var btc = link![(link!.IndexOf("amount=", StringComparison.Ordinal) + 7)..];
        await stack.Bitcoind.SendToAddressAsync(
            BitcoinAddress.Create(address, Network.RegTest),
            NBitcoin.Money.Parse(btc),
            new SendToAddressParameters { Replaceable = false },
            Ct);
        await page.Locator("[data-testid=status][data-state=Confirming]").WaitForAsync(new() { Timeout = 60_000 });
        await stack.Bitcoind.GenerateAsync(1, Ct);
        await page.GetByText("Paid. It's in your library.").WaitForAsync(new() { Timeout = 60_000 });

        Assert.Equal(0, await page.Locator("figure svg").CountAsync());
        Assert.Empty(errors);
        await worker.StopAsync(Ct);
    }

    private async Task<(string DeveloperSlug, string TitleSlug)> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var options = new DbContextOptionsBuilder<Infrastructure.FreesideDbContext>();
        Infrastructure.FreesideDbContextOptions.Configure(options, RegtestStack.AppDatabase);
        await using var db = new Infrastructure.FreesideDbContext(options.Options);
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + suffix, "Regtest Studio", now);
        var title = new Title(Guid.NewGuid(), developer.Id, "game-" + suffix, "Regtest Game", now);
        title.SetPrice(TitlePrice.Fixed(PriceAmount.Usd(1_500)), now);
        title.List(adultTitlesOpen: false, now);
        db.Users.Add(user);
        db.Developers.Add(developer);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);

        // The developer's watch-only store is the fixture's store (#83 provisions real ones).
        await using var connection = new NpgsqlConnection(RegtestStack.AppDatabase);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            INSERT INTO onchain_payout_stores (id, developer_id, btcpay_store_id, network, script_type, descriptor_protected, descriptor_sha256, correlation_id, created_at)
            VALUES (@id, @developer, @store, 'Regtest', 'P2wpkh', 'fixture-store', @sha, 'regtest-seed', now())
            """, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("developer", developer.Id);
        command.Parameters.AddWithValue("store", stack.StoreId);
        command.Parameters.AddWithValue("sha", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        await command.ExecuteNonQueryAsync(Ct);
        return (developer.Slug, title.Slug);
    }

    private Dictionary<string, string?> Settings(string secret) => new()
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
        ["Btcpay:BaseUrl"] = RegtestStack.BtcpayUrl.ToString(),
        ["Btcpay:ApiKey"] = stack.RailApiKey,
        ["Btcpay:StartupCheckTimeout"] = "00:00:10",
        ["Btcpay:Stores:0:StoreId"] = stack.StoreId,
        ["Btcpay:Stores:0:WebhookSecret"] = secret,
        ["Payments:RateAdapter"] = "Fake",
        ["Payments:PayoutPlanAdapter"] = "Fake",
        ["WorkQueues:PollInterval"] = "00:00:00.200",
    };

    private static IHost BuildWorker(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        WorkerServices.Configure(builder.Services, builder.Configuration);
        return builder.Build();
    }

    /// <summary>The real Web host on Kestrel on every interface, so BTCPay's container can reach it.</summary>
    private sealed class Web : WebApplicationFactory<Program>
    {
        private readonly Dictionary<string, string?> _settings;

        public Web(Dictionary<string, string?> settings, int port)
        {
            _settings = settings;
            UseKestrel(kestrel => kestrel.Listen(IPAddress.Any, port));
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in _settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(_settings));
        }
    }
}
