using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NBitcoin;

namespace Freeside.Infrastructure.Tests.Payments.Lnurl;

/// <summary>
/// A Lightning Address provider with LUD-21 on Kestrel at 127.0.0.1, which a test can make
/// misbehave. <see cref="Address"/> is <c>dev@127.0.0.1:port</c>.
/// </summary>
internal sealed class FakeLnurlProvider : IAsyncDisposable
{
    public const string Metadata = """[["text/plain","Freeside test payment"]]""";

    private readonly WebApplication _app;
    private readonly Key _node = new();

    private FakeLnurlProvider(WebApplication app) => _app = app;

    public LnurlMisbehavior Mode { get; set; }

    public string Address { get; private set; } = "";

    public long MinSendable { get; set; } = 1_000;

    public long MaxSendable { get; set; } = 1_000_000_000;

    public int ExpirySeconds { get; set; } = 600;

    public ConcurrentDictionary<string, Invoice> Invoices { get; } = new(StringComparer.Ordinal);

    public sealed record Invoice(string Pr, byte[] Preimage, bool Settled);

    public static async Task<FakeLnurlProvider> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var fake = new FakeLnurlProvider(app);
        fake.Map();
        await app.StartAsync();
        var port = new Uri(app.Urls.First()).Port;
        fake.Address = $"dev@127.0.0.1:{port}";
        return fake;
    }

    /// <summary>The buyer pays.</summary>
    public void Pay(string paymentHash) => Invoices[paymentHash] = Invoices[paymentHash] with { Settled = true };

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private string Base => _app.Urls.First();

    private void Map()
    {
        _app.MapGet("/.well-known/lnurlp/{name}", (string name) => Mode switch
        {
            LnurlMisbehavior.Down => Results.StatusCode(500),
            LnurlMisbehavior.RedirectsToMetadata => Results.Redirect("http://169.254.169.254/latest/meta-data"),
            LnurlMisbehavior.HugeResponse => Results.Text(new string(' ', 70_000) + "{}", "application/json"),
            _ => Results.Text($$"""
                {"tag":"payRequest","callback":"{{(Mode == LnurlMisbehavior.HttpsElsewhereCallback ? "ftp://example.test/cb" : $"{Base}/cb/{name}")}}","minSendable":{{MinSendable}},"maxSendable":{{MaxSendable}},"metadata":{{System.Text.Json.JsonSerializer.Serialize(Metadata)}}}
                """, "application/json"),
        });
        _app.MapGet("/cb/{name}", (string name, long amount) =>
        {
            var preimage = RandomNumberGenerator.GetBytes(32);
            var hash = SHA256.HashData(preimage);
            var descriptionHash = SHA256.HashData(Encoding.UTF8.GetBytes(Mode == LnurlMisbehavior.WrongDescriptionHash ? "something else" : Metadata));
            var pr = Bolt11.Encode(_node, Mode == LnurlMisbehavior.MainnetInvoice ? "lnbc" : "lnbcrt", Mode == LnurlMisbehavior.WrongAmount ? amount + 1_000 : amount,
                hash, descriptionHash, DateTimeOffset.UtcNow, ExpirySeconds);
            var hex = Convert.ToHexStringLower(hash);
            Invoices[hex] = new Invoice(pr, preimage, false);
            var verify = Mode == LnurlMisbehavior.NoVerifyUrl ? "" : $""","verify":"{Base}/verify/{hex}" """;
            return Results.Text($$"""{"pr":"{{pr}}","routes":[]{{verify}}}""", "application/json");
        });
        _app.MapGet("/verify/{hash}", (string hash) =>
        {
            if (Mode == LnurlMisbehavior.Down)
            {
                return Results.StatusCode(503);
            }

            var invoice = Invoices[hash];
            var settled = invoice.Settled || Mode is LnurlMisbehavior.SettledWithWrongPreimage or LnurlMisbehavior.SettledWithoutPreimage;
            var preimage = Mode switch
            {
                LnurlMisbehavior.SettledWithWrongPreimage => $"\"{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}\"",
                LnurlMisbehavior.SettledWithoutPreimage => "null",
                _ => invoice.Settled ? $"\"{Convert.ToHexStringLower(invoice.Preimage)}\"" : "null",
            };
            var pr = Mode == LnurlMisbehavior.VerifyDescribesAnotherInvoice ? Invoices.Values.First(i => i.Pr != invoice.Pr).Pr : invoice.Pr;
            return Results.Text($$"""{"status":"OK","settled":{{(settled ? "true" : "false")}},"preimage":{{preimage}},"pr":"{{pr}}"}""", "application/json");
        });
    }
}

/// <summary>What the fake provider does wrong.</summary>
public enum LnurlMisbehavior
{
    None,
    NoVerifyUrl,
    WrongAmount,
    WrongDescriptionHash,
    MainnetInvoice,
    Down,
    SettledWithWrongPreimage,
    SettledWithoutPreimage,
    VerifyDescribesAnotherInvoice,
    RedirectsToMetadata,
    HugeResponse,
    HttpsElsewhereCallback,
}
