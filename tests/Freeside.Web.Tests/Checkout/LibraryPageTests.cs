using System.Net;
using System.Text.RegularExpressions;
using Freeside.Core.Catalog;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Checkout;

/// <summary>
/// The library (#100; project.md P3): what a buyer owns stays theirs whatever happens to the title
/// or developer; frozen copies show as frozen and revoked ones go; guests open theirs with a
/// claim code.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed partial class LibraryPageTests(AuthServices services)
{
    private static readonly Uri _library = new("/library", UriKind.Relative);

    private static readonly Dictionary<string, string?> _fakes = new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
        ["Payments:PayoutPlanAdapter"] = "Fake",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_guest_opens_their_library_with_the_claim_code_and_sees_every_installer()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        var (title, code) = await BuyAsync(factory, client);
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Windows, "1.0.0");
        await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.0.0");

        using var fresh = factory.CreateClient();
        Assert.Contains("data-testid=\"empty\"", await fresh.GetStringAsync(_library, Ct), StringComparison.Ordinal);

        using var claimed = await PostAsync(fresh, "Claim", ("ClaimCode", code!));
        Assert.Equal(HttpStatusCode.Redirect, claimed.StatusCode);
        var html = await fresh.GetStringAsync(_library, Ct);

        Assert.Contains(title.Name, html, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(html, "data-testid=\"build\""));
        Assert.DoesNotContain(code!, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_claim_code_opens_nothing()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();

        using var response = await PostAsync(client, "Claim", ("ClaimCode", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("match a purchase", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.DoesNotContain("freeside-library=", string.Join(';', response.Headers.TryGetValues("Set-Cookie", out var c) ? c : []), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("delist")]
    [InlineData("pause")]
    [InlineData("close")]
    public async Task Nothing_the_developer_or_store_does_removes_a_title_from_a_library(string what)
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (title, _) = await BuyAsync(factory, client);
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.MacOS, "2.1");

        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            var now = DateTimeOffset.UtcNow;
            switch (what)
            {
                case "delist":
                    db.Titles.Single(t => t.Id == titleId).Delist(now);
                    break;
                case "pause":
                    // Also how unpaid fees stop a developer's sales (project.md §4.4).
                    db.Developers.Single(d => d.Id == title.DeveloperId).Pause(now);
                    break;
                default:
                    db.Developers.Single(d => d.Id == title.DeveloperId).Close(now);
                    break;
            }

            await db.SaveChangesAsync(Ct);
        }

        var html = await client.GetStringAsync(_library, Ct);
        Assert.Contains(title.Name, html, StringComparison.Ordinal);
        Assert.Contains("macOS", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"frozen\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_frozen_copy_shows_as_frozen_and_a_revoked_one_is_gone()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (title, _) = await BuyAsync(factory, client);

        await SetEntitlementAsync(title, "Frozen");
        Assert.Contains("data-testid=\"frozen\"", await client.GetStringAsync(_library, Ct), StringComparison.Ordinal);

        await SetEntitlementAsync(title, "Revoked");
        Assert.DoesNotContain(title.Name, await client.GetStringAsync(_library, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_buyer_never_sees_another_buyers_titles()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var buyer = factory.CreateClient();
        await SignedIn.AccountAsync(services, buyer);
        var (title, _) = await BuyAsync(factory, buyer);

        using var other = factory.CreateClient();
        await SignedIn.AccountAsync(services, other);

        Assert.DoesNotContain(title.Name, await other.GetStringAsync(_library, Ct), StringComparison.Ordinal);
    }

    private async Task SetEntitlementAsync(CheckoutSeed.SeededTitle title, string status) =>
        await PostgresFixture.ExecuteAsync(services.Postgres.SuperuserConnectionString,
            "UPDATE entitlements SET status = @status FROM titles WHERE titles.id = entitlements.title_id AND titles.developer_id = @developer",
            ("status", status), ("developer", title.DeveloperId));

    /// <summary>Checks out a new title and settles it on the fake Strike rail. Returns the claim code for a guest.</summary>
    [Fact]
    public async Task A_code_added_to_an_account_opens_through_the_account_and_no_longer_on_its_own()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var guest = factory.CreateClient();
        var (title, code) = await BuyAsync(factory, guest);

        using var buyer = factory.CreateClient();
        await SignedIn.AccountAsync(services, buyer);
        using var added = await PostAsync(buyer, "Claim", ("ClaimCode", code!));
        var html = await added.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        Assert.Contains("Added 1 purchase to your account.", html, StringComparison.Ordinal);
        Assert.Contains(title.Name, await buyer.GetStringAsync(_library, Ct), StringComparison.Ordinal);

        using var other = factory.CreateClient();
        using var reopened = await PostAsync(other, "Claim", ("ClaimCode", code!));
        Assert.Contains("match a purchase", await reopened.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE entry_type = 'claim.code' AND next_state = 'Attached' AND subject_id = '{Infrastructure.Checkout.ClaimTokens.Hash(code!)}'"));
    }

    [Fact]
    public async Task Codes_opened_in_the_browser_are_added_when_the_buyer_signs_in()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        var (title, code) = await BuyAsync(factory, client);
        using (var claimed = await PostAsync(client, "Claim", ("ClaimCode", code!)))
        {
            Assert.Equal(HttpStatusCode.Redirect, claimed.StatusCode);
        }

        await SignedIn.AccountAsync(services, client);
        Assert.Contains("data-testid=\"attach\"", await client.GetStringAsync(_library, Ct), StringComparison.Ordinal);
        using var attached = await PostAsync(client, "Attach");

        Assert.Contains("Added 1 purchase", await attached.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Contains("freeside-library=;", string.Join(';', attached.Headers.GetValues("Set-Cookie")), StringComparison.Ordinal);
        Assert.Contains(title.Name, await client.GetStringAsync(_library, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_replaced_code_stops_working_and_the_new_one_opens_everything_including_after_adding_it_to_an_account()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var guest = factory.CreateClient();
        var (title, code) = await BuyAsync(factory, guest);

        using var replaced = await PostAsync(guest, "Replace", ("ClaimCode", code!));
        var html = await replaced.Content.ReadAsStringAsync(Ct);
        var fresh = NewCode().Match(html).Groups[1].Value;

        Assert.Equal(43, fresh.Length);
        Assert.NotEqual(code, fresh);
        Assert.Contains(title.Name, html, StringComparison.Ordinal);

        using var other = factory.CreateClient();
        using (var old = await PostAsync(other, "Claim", ("ClaimCode", code!)))
        {
            Assert.Contains("match a purchase", await old.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var again = await PostAsync(other, "Replace", ("ClaimCode", code!)))
        {
            Assert.Contains("match a purchase", await again.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // The browser that replaced it keeps its library through the new code.
        Assert.Contains(title.Name, await guest.GetStringAsync(_library, Ct), StringComparison.Ordinal);

        using var buyer = factory.CreateClient();
        await SignedIn.AccountAsync(services, buyer);
        using (var added = await PostAsync(buyer, "Claim", ("ClaimCode", fresh)))
        {
            Assert.Contains("Added 1 purchase", await added.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Contains(title.Name, await buyer.GetStringAsync(_library, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_code_attempts_are_rate_limited()
    {
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?>(_fakes) { ["Auth:RateLimit:PermitLimit"] = "2" });
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var response = await PostAsync(client, "Claim", ("ClaimCode", new string('A', 43)));
            statuses.Add(response.StatusCode);
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], statuses);
    }

    [Fact]
    public async Task The_export_has_every_title_with_a_receipt_that_verifies_offline_and_a_tampered_one_fails()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (title, _) = await BuyAsync(factory, client);
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.0.0");

        using var signer = new Infrastructure.Receipts.LocalReceiptSigner();
        await using (var db = PostgresFixture.CreateContext(services.AppConnectionString))
        {
            var signing = new Infrastructure.Receipts.ReceiptSigning(db, new Infrastructure.Persistence.EfUnitOfWork(db), new Infrastructure.Ledger.EfLedgerWriter(db), signer, TimeProvider.System);
            while (await signing.SignPendingAsync(Ct) > 0)
            {
            }
        }

        using var response = await client.GetAsync(new Uri("/library?handler=Export", UriKind.Relative), Ct);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        using var export = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = export.RootElement;
        Assert.Equal("freeside-library-export", root.GetProperty("format").GetString());

        var owned = Assert.Single(root.GetProperty("titles").EnumerateArray());
        Assert.Equal(title.Name, owned.GetProperty("name").GetString());
        Assert.Single(owned.GetProperty("builds").EnumerateArray());
        var receipt = Assert.Single(owned.GetProperty("receipts").EnumerateArray());
        var jws = receipt.GetProperty("jws").GetString()!;

        // Verify with only what the export carries: the key set and the JWS.
        var kid = receipt.GetProperty("key_id").GetString();
        var jwk = root.GetProperty("receipt_keys").EnumerateArray().Single(k => k.GetProperty("kid").GetString() == kid);
        var key = new Infrastructure.Receipts.ReceiptPublicKey(jwk.GetProperty("x").GetString()!, jwk.GetProperty("y").GetString()!);
        var payload = Infrastructure.Receipts.ReceiptSigning.Verify(jws, key);
        Assert.NotNull(payload);
        using (var signed = System.Text.Json.JsonDocument.Parse(payload))
        {
            Assert.Equal(title.Name, signed.RootElement.GetProperty("lines")[0].GetProperty("name").GetString());
            Assert.Equal(receipt.GetProperty("payload").GetProperty("order").GetString(), signed.RootElement.GetProperty("order").GetString());
        }

        var parts = jws.Split('.');
        var forged = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(payload.Replace("\"usd_minor\":500", "\"usd_minor\":1", StringComparison.Ordinal)));
        Assert.Null(Infrastructure.Receipts.ReceiptSigning.Verify($"{parts[0]}.{forged}.{parts[2]}", key));
        using var other = new Infrastructure.Receipts.LocalReceiptSigner();
        Assert.Null(Infrastructure.Receipts.ReceiptSigning.Verify(jws, await other.PublicKeyAsync(Ct)));

        // The key set is public, and a signed receipt can't be signed again.
        using var keys = System.Text.Json.JsonDocument.Parse(await factory.CreateClient().GetStringAsync(new Uri("/.well-known/freeside-receipt-keys.json", UriKind.Relative), Ct));
        Assert.Contains(keys.RootElement.GetProperty("keys").EnumerateArray(), k => k.GetProperty("kid").GetString() == kid);
        var resign = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () =>
            await PostgresFixture.ScalarAsync<int>(services.AppConnectionString, $"UPDATE receipts SET jws = 'x' WHERE id = '{receipt.GetProperty("receipt_id").GetString()}' RETURNING 1"));
        Assert.Contains("already signed", resign.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_a_never_downloaded_older_build_can_be_withdrawn_and_it_can_be_restored_within_the_grace_period()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var factory = new AuthWebFactory(services, new Dictionary<string, string?>(_fakes) { ["Artifacts:Adapter"] = "Fake" }) { Clock = clock };
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        var (title, _) = await BuyAsync(factory, client);
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        var downloaded = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.0");
        var unused = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.1");
        var current = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.2");
        Core.Orders.EntitlementHolder[] holders = [Core.Orders.EntitlementHolder.ForAccount(account)];

        using var scope = factory.Services.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<Infrastructure.Catalog.BuildRetention>();
        var downloads = scope.ServiceProvider.GetRequiredService<Infrastructure.Artifacts.DownloadService>();
        Assert.NotNull((await downloads.AuthorizeAsync(holders, downloaded, Ct)).Url);

        var refusals = new List<string>();
        foreach (var build in new[] { downloaded, current })
        {
            refusals.Add((await Assert.ThrowsAsync<Infrastructure.Catalog.BuildRetentionRefusedException>(() => retention.WithdrawAsync(title.DeveloperId, build, "test", null, Ct))).Message);
        }

        Assert.Contains("downloaded", refusals[0], StringComparison.Ordinal);
        Assert.Contains("current build", refusals[1], StringComparison.Ordinal);
        await Assert.ThrowsAsync<Infrastructure.Catalog.BuildRetentionRefusedException>(() => retention.WithdrawAsync(Guid.NewGuid(), unused, "test", null, Ct));

        // Owners see every version until a build is withdrawn; then it is gone from the library and downloads.
        Assert.Equal(3, Regex.Count(await client.GetStringAsync(_library, Ct), "data-testid=\"build\""));
        await retention.WithdrawAsync(title.DeveloperId, unused, "test", "wrong file", Ct);
        Assert.Equal(2, Regex.Count(await client.GetStringAsync(_library, Ct), "data-testid=\"build\""));
        Assert.Equal(Infrastructure.Artifacts.DownloadRefusal.NotOwned, (await downloads.AuthorizeAsync(holders, unused, Ct)).Refusal);

        await retention.RestoreAsync(title.DeveloperId, unused, "test", Ct);
        Assert.Equal(3, Regex.Count(await client.GetStringAsync(_library, Ct), "data-testid=\"build\""));

        await retention.WithdrawAsync(title.DeveloperId, unused, "test", null, Ct);
        clock.Advance(Infrastructure.Catalog.BuildRetention.Grace + TimeSpan.FromMinutes(1));
        var late = await Assert.ThrowsAsync<Infrastructure.Catalog.BuildRetentionRefusedException>(() => retention.RestoreAsync(title.DeveloperId, unused, "test", Ct));
        Assert.Contains("30 days", late.Message, StringComparison.Ordinal);
        Assert.Equal(3L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE entry_type = 'build.retention' AND subject_id = '{unused}'"));
    }

    private async Task<(CheckoutSeed.SeededTitle Title, string? ClaimCode)> BuyAsync(AuthWebFactory factory, HttpClient client)
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UsState"] = "TX",
            ["Zip"] = "78701",
            ["__RequestVerificationToken"] = token,
        }))
        using (var started = await client.PostAsync(title.StartPage, form, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        }

        var pay = await client.GetStringAsync(new Uri("/checkout/pay", UriKind.Relative), Ct);
        var code = ClaimCode().Match(pay) is { Success: true } match ? match.Groups[1].Value : null;
        var invoice = await CheckoutSeed.LatestInvoiceAsync(services.AppConnectionString, title.DeveloperId);
        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().Settle(invoice);
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(invoice, "test", null, Ct);
        return (title, code);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, _library);
        using var form = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)).Append(KeyValuePair.Create("__RequestVerificationToken", token)));
        return await client.PostAsync(new Uri($"/library?handler={handler}", UriKind.Relative), form, Ct);
    }

    [GeneratedRegex("data-testid=\"new-claim-code\">([A-Za-z0-9_-]{43})</code>")]
    private static partial Regex NewCode();

    [GeneratedRegex("<code>([A-Za-z0-9_-]{43})</code>")]
    private static partial Regex ClaimCode();
}
