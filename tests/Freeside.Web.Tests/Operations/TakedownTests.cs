using System.Net;
using System.Text.RegularExpressions;
using Freeside.Core.Catalog;
using Freeside.Core.Orders;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Artifacts;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Operations;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Accounts;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Tests.Operations;

/// <summary>
/// Operator takedowns (#249, ADR 0016): a hold takes a title off sale and nothing else (P3); a
/// malware block is the one exception to P3, for the blocked bytes only.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed partial class TakedownTests(AuthServices services)
{
    private static readonly Uri _library = new("/library", UriKind.Relative);

    private static readonly Dictionary<string, string?> _fakes = new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
        ["Payments:PayoutPlanAdapter"] = "Fake",
        ["Artifacts:Adapter"] = "Fake",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_hold_needs_a_step_up_takes_the_title_off_sale_until_lifted_and_owners_keep_downloading()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        var cookies = new CookieContainer();
        using var client = factory.CreateDefaultClient(factory.Origin, new CookieContainerHandler(cookies));
        var account = await SignedIn.AccountAsync(services, client);
        var title = await BuyAsync(factory, client);
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        var build = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.0");
        MakeOperator(factory, account);
        await AddPasskeyAsync(factory, account);
        var developerSlug = await PostgresFixture.ScalarAsync<string>(services.AppConnectionString, $"SELECT slug FROM developers WHERE id = '{title.DeveloperId}'");

        // No step-up: refused, and the title stays on sale.
        using (var refused = await PostAsync(client, "Hold", ("Title", $"{developerSlug}/{title.Slug}"), ("Reason", "reported as a scam")))
        {
            Assert.Contains(Pages.Operations.IndexModel.StepUpRequired, WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        Assert.Equal("Listed", await StatusAsync(titleId));
        StepUp(factory, cookies, account);

        using (var held = await PostAsync(client, "Hold", ("Title", $"{developerSlug}/{title.Slug}"), ("Reason", "reported as a scam")))
        {
            Assert.Contains("is on hold", WebUtility.HtmlDecode(await held.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        Assert.Equal("Delisted", await StatusAsync(titleId));
        Assert.Contains($"data-title-id=\"{titleId:D}\"", await client.GetStringAsync(new Uri("/operator", UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE entry_type = '{Takedowns.HoldEntryType}' AND subject_id = '{titleId:D}' AND actor = 'operator:{account:D}' AND next_state = 'Held'"));
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM outbox_messages WHERE message_type = '{Takedowns.EmailMessageType}' AND payload->>'Kind' = '3'"
            + $" AND (payload->>'RecordId')::bigint = (SELECT id FROM title_holds WHERE title_id = '{titleId:D}' ORDER BY id DESC LIMIT 1)"));

        // The developer can't relist while it holds; owners still download (P3).
        using (var scope = factory.Services.CreateScope())
        {
            var listing = scope.ServiceProvider.GetRequiredService<TitleListing>();
            var refusal = await Assert.ThrowsAsync<ListingRefusedException>(() => listing.ListAsync(title.DeveloperId, titleId, "test", "c", ownershipAttested: true, Ct));
            Assert.Contains("reviews a problem", refusal.Message, StringComparison.Ordinal);
            Assert.NotNull((await scope.ServiceProvider.GetRequiredService<DownloadService>().AuthorizeAsync([EntitlementHolder.ForAccount(account)], build, Ct)).Url);
            await Assert.ThrowsAsync<TakedownRefusedException>(() => scope.ServiceProvider.GetRequiredService<Takedowns>().HoldAsync(titleId.ToString("D"), "operator:test", "again", Ct));
        }

        using (var lifted = await PostAsync(client, "Lift", ("Title", titleId.ToString("D")), ("Reason", "report was unfounded")))
        {
            Assert.Contains("Hold lifted", WebUtility.HtmlDecode(await lifted.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        // Lifting doesn't relist; the developer does.
        Assert.Equal("Delisted", await StatusAsync(titleId));
        using (var scope = factory.Services.CreateScope())
        {
            // Past the hold now; the seeded title stops at the listing fee instead.
            var next = await Assert.ThrowsAsync<ListingRefusedException>(() => scope.ServiceProvider.GetRequiredService<TitleListing>().ListAsync(title.DeveloperId, titleId, "test", "c", ownershipAttested: true, Ct));
            Assert.DoesNotContain("reviews a problem", next.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_malware_block_stops_every_download_of_those_bytes_notifies_owners_and_can_be_undone()
    {
        await using var factory = new AuthWebFactory(services, _fakes);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        var title = await BuyAsync(factory, client);
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        var bad = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Windows, "1.0");
        var good = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, BuildOs.Linux, "1.0");
        var sha = await PostgresFixture.ScalarAsync<string>(services.AppConnectionString, $"SELECT artifact_sha256 FROM builds WHERE id = '{bad}'");

        // The same bytes published again later as a newer version are covered by the same block.
        var copy = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, "1.1", sha, 123_456_789, "game-1.1-windows.zip");
        EntitlementHolder[] holders = [EntitlementHolder.ForAccount(account)];

        using var scope = factory.Services.CreateScope();
        var downloads = scope.ServiceProvider.GetRequiredService<DownloadService>();
        var takedowns = scope.ServiceProvider.GetRequiredService<Takedowns>();

        // Downloaded, so ordinary P3 rules keep it for good (#103).
        Assert.NotNull((await downloads.AuthorizeAsync(holders, bad, Ct)).Url);
        await Assert.ThrowsAsync<Infrastructure.Catalog.BuildRetentionRefusedException>(() =>
            scope.ServiceProvider.GetRequiredService<Infrastructure.Catalog.BuildRetention>().WithdrawAsync(title.DeveloperId, bad, "test", null, Ct));

        // Only the two ADR 0016 codes, and a reason, allow a block.
        await Assert.ThrowsAsync<TakedownRefusedException>(() => takedowns.BlockAsync(bad.ToString("D"), (BlockCode)99, "operator:test", "nope", Ct));
        await Assert.ThrowsAsync<TakedownRefusedException>(() => takedowns.BlockAsync(bad.ToString("D"), BlockCode.ConfirmedScanHit, "operator:test", " ", Ct));
        Assert.Equal(sha, await takedowns.BlockAsync(sha.ToUpperInvariant(), BlockCode.ConfirmedScanHit, "operator:test", "Defender rescan: Trojan:Win32/Example", Ct));
        await Assert.ThrowsAsync<TakedownRefusedException>(() => takedowns.BlockAsync(copy.ToString("D"), BlockCode.ConfirmedReport, "operator:test", "again", Ct));

        // Both copies of the bytes are refused and gone from the library, with a notice and the checksum.
        Assert.Equal(DownloadRefusal.Blocked, (await downloads.AuthorizeAsync(holders, bad, Ct)).Refusal);
        Assert.Equal(DownloadRefusal.Blocked, (await downloads.AuthorizeAsync(holders, copy, Ct)).Refusal);
        Assert.NotNull((await downloads.AuthorizeAsync(holders, good, Ct)).Url);
        var html = await client.GetStringAsync(_library, Ct);
        Assert.Equal(1, Regex.Count(html, "data-testid=\"build\""));
        Assert.Equal(2, Regex.Count(html, "data-testid=\"blocked-build\""));
        Assert.Contains(sha, html, StringComparison.Ordinal);

        // The title is held, the owner and developer are emailed, and it's all on the ledger.
        Assert.Equal("Delisted", await StatusAsync(titleId));
        Assert.True(await PostgresFixture.ScalarAsync<bool>(services.AppConnectionString, $"SELECT action = 'Placed' FROM title_holds WHERE title_id = '{titleId:D}' ORDER BY id DESC LIMIT 1"));
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM outbox_messages WHERE message_type = '{Takedowns.EmailMessageType}' AND payload::text LIKE '%{account:D}%'"));
        Assert.Equal(1L, await CountAsync($"SELECT count(*) FROM ledger_entries WHERE entry_type = '{Takedowns.BlockEntryType}' AND subject_id = '{bad:D}' AND next_state = 'Blocked' AND reason LIKE 'ConfirmedScanHit: %{sha}%'"));

        // A wrong block is undone in full; the hold stays until lifted.
        await takedowns.UnblockAsync(sha, "operator:test", "false positive per vendor", Ct);
        Assert.NotNull((await downloads.AuthorizeAsync(holders, bad, Ct)).Url);
        Assert.Equal(3, Regex.Count(await client.GetStringAsync(_library, Ct), "data-testid=\"build\""));
        await Assert.ThrowsAsync<TakedownRefusedException>(() => takedowns.UnblockAsync(sha, "operator:test", "twice", Ct));
        Assert.Equal("Delisted", await StatusAsync(titleId));

        // The history is insert-only for the app.
        await Assert.ThrowsAsync<Npgsql.PostgresException>(async () =>
            await PostgresFixture.ScalarAsync<int>(services.AppConnectionString, $"UPDATE artifact_blocks SET action = 'Lifted' WHERE artifact_sha256 = '{sha}' RETURNING 1"));
    }

    private static void MakeOperator(AuthWebFactory factory, Guid account) =>
        factory.Services.GetRequiredService<IOptionsMonitor<OperatorOptions>>().CurrentValue.AccountIds.Add(account);

    private static void StepUp(AuthWebFactory factory, CookieContainer cookies, Guid account) =>
        cookies.Add(factory.Origin, new Cookie(PasskeyStepUp.CookieName, factory.Services.GetRequiredService<PasskeyStepUp>().Mint(account)) { Secure = true, Path = "/" });

    private static async Task AddPasskeyAsync(AuthWebFactory factory, Guid account)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<FreesideUser>>();
        var user = await users.FindByIdAsync(account.ToString("D")) ?? throw new InvalidOperationException("No user.");
        var passkey = new UserPasskeyInfo(Guid.NewGuid().ToByteArray(), [1, 2, 3], DateTimeOffset.UtcNow, 0, ["internal"], true, false, false, [1], [1]);
        Assert.True((await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded);
    }

    private async Task<CheckoutSeed.SeededTitle> BuyAsync(AuthWebFactory factory, HttpClient client)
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

        await client.GetStringAsync(new Uri("/checkout/pay", UriKind.Relative), Ct);
        var invoice = await CheckoutSeed.LatestInvoiceAsync(services.AppConnectionString, title.DeveloperId);
        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().Settle(invoice);
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(invoice, "test", null, Ct);
        return title;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri("/account", UriKind.Relative));
        using var form = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)).Append(KeyValuePair.Create("__RequestVerificationToken", token)));
        return await client.PostAsync(new Uri($"/operator?handler={handler}", UriKind.Relative), form, Ct);
    }

    private Task<string> StatusAsync(Guid titleId) =>
        PostgresFixture.ScalarAsync<string>(services.AppConnectionString, $"SELECT status FROM titles WHERE id = '{titleId:D}'");

    private Task<long> CountAsync(string sql) => PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, sql);
}
