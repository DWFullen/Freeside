using System.Net;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Operations;
using Freeside.Infrastructure.Tests;
using Freeside.Infrastructure.Uploads;
using Freeside.Web.Accounts;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Tests.Operations;

/// <summary>
/// The operator console (#80): operators come from configuration and need a passkey; every
/// answer needs a fresh step-up and a reason, and reaches the ledger with the operator's identity.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class OperatorConsoleTests(AuthServices services)
{
    private static readonly Uri _page = new("/operator", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Anyone_not_listed_as_an_operator_gets_a_404()
    {
        await using var factory = new AuthWebFactory(services);
        using var anonymous = factory.CreateClient();
        using (var response = await anonymous.GetAsync(_page, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        using var signedIn = await client.GetAsync(_page, Ct);
        Assert.Equal(HttpStatusCode.NotFound, signedIn.StatusCode);
    }

    [Fact]
    public async Task An_operator_without_a_passkey_sees_nothing_and_cannot_answer()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        MakeOperator(factory, account);

        var html = await client.GetStringAsync(_page, Ct);
        Assert.Contains("data-testid=\"needs-passkey\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"queue\"", html, StringComparison.Ordinal);
        using var answer = await ResolveAsync(client, ReviewKind.Uploads, Guid.NewGuid().ToString("D"), ReviewAction.Close, "looks fine");
        Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
    }

    [Fact]
    public async Task Answers_need_a_step_up_and_a_reason_and_go_to_the_ledger_with_the_operator()
    {
        await using var factory = new AuthWebFactory(services);
        var cookies = new CookieContainer();
        using var client = factory.CreateDefaultClient(factory.Origin, new CookieContainerHandler(cookies));
        var account = await SignedIn.AccountAsync(services, client);
        MakeOperator(factory, account);
        await AddPasskeyAsync(factory, account);

        // Something waiting: a developer's uploads under review, and a drift row.
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, Core.Catalog.PriceAmount.Usd(500));
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<UploadReviews>().OpenAsync(title.DeveloperId, "malware scan hit on a test upload", Ct);
        }

        var drift = await PostgresFixture.ScalarAsync<long>(
            services.Postgres.SuperuserConnectionString,
            $"INSERT INTO reconciliation_drift (day, rail, account, external_id, order_ref, kind, detail, recorded_at) VALUES (current_date, 'strike', 'acct', 'inv-{Guid.NewGuid():N}', 'ref', 'state', 'AwaitingPayment → Paid', now()) RETURNING id");

        var html = await client.GetStringAsync(_page, Ct);
        Assert.Contains($"data-key=\"{title.DeveloperId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-key=\"{drift}\"", html, StringComparison.Ordinal);

        // No step-up yet: refused, nothing written.
        using (var refused = await ResolveAsync(client, ReviewKind.Uploads, title.DeveloperId.ToString("D"), ReviewAction.Close, "false positive"))
        {
            Assert.Contains(Pages.Operations.IndexModel.StepUpRequired, WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        cookies.Add(factory.Origin, new Cookie(PasskeyStepUp.CookieName, factory.Services.GetRequiredService<PasskeyStepUp>().Mint(account)) { Secure = true, Path = "/" });

        // A reason is required.
        using (var noReason = await ResolveAsync(client, ReviewKind.Uploads, title.DeveloperId.ToString("D"), ReviewAction.Close, " "))
        {
            Assert.Contains("Give a reason", WebUtility.HtmlDecode(await noReason.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        // An action the kind doesn't take is refused.
        using (var wrong = await ResolveAsync(client, ReviewKind.Uploads, title.DeveloperId.ToString("D"), ReviewAction.Approve, "nope"))
        {
            Assert.Contains("doesn't apply", WebUtility.HtmlDecode(await wrong.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        using (var closed = await ResolveAsync(client, ReviewKind.Uploads, title.DeveloperId.ToString("D"), ReviewAction.Close, "false positive"))
        {
            Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
            Assert.Contains("Close recorded", WebUtility.HtmlDecode(await closed.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        Assert.Equal($"operator:{account:D}", await PostgresFixture.ScalarAsync<string>(
            services.AppConnectionString,
            $"SELECT actor FROM ledger_entries WHERE subject_type = 'developer-uploads' AND subject_id = '{title.DeveloperId:D}' AND entry_type = 'upload-review.closed'"));

        using (var acknowledged = await ResolveAsync(client, ReviewKind.Drift, drift.ToString(System.Globalization.CultureInfo.InvariantCulture), ReviewAction.Acknowledge, "webhook replayed by hand"))
        {
            Assert.Contains("Acknowledge recorded", WebUtility.HtmlDecode(await acknowledged.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        Assert.Equal($"operator:{account:D}", await PostgresFixture.ScalarAsync<string>(
            services.AppConnectionString,
            $"SELECT operator_id FROM review_resolutions WHERE kind = 'Drift' AND key = '{drift}'"));
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(
            services.AppConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE subject_type = 'review' AND subject_id = 'Drift:{drift}' AND actor = 'operator:{account:D}' AND reason = 'webhook replayed by hand'"));

        // Both are gone from the queue; answering again is refused.
        html = await client.GetStringAsync(_page, Ct);
        Assert.DoesNotContain($"data-key=\"{title.DeveloperId:D}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-key=\"{drift}\"", html, StringComparison.Ordinal);
        using var again = await ResolveAsync(client, ReviewKind.Drift, drift.ToString(System.Globalization.CultureInfo.InvariantCulture), ReviewAction.Acknowledge, "twice");
        Assert.Contains("isn't waiting for review", WebUtility.HtmlDecode(await again.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Dead_row_is_listed_and_retrying_it_needs_a_step_up_and_a_reason()
    {
        await using var factory = new AuthWebFactory(services);
        var cookies = new CookieContainer();
        using var client = factory.CreateDefaultClient(factory.Origin, new CookieContainerHandler(cookies));
        var account = await SignedIn.AccountAsync(services, client);
        MakeOperator(factory, account);
        await AddPasskeyAsync(factory, account);
        var type = $"test.dead.{Guid.NewGuid():N}";
        var id = await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, $"""
            INSERT INTO jobs (job_type, payload, status, attempts, completed_at, created_at, last_error, max_attempts)
            VALUES ('{type}', '{"{"}{"}"}'::jsonb, 'Dead', 10, now() - interval '1 hour', now() - interval '2 hours', 'System.TimeoutException: provider timed out', 10)
            RETURNING id
            """);

        var html = WebUtility.HtmlDecode(await client.GetStringAsync(_page, Ct));
        Assert.Contains($"data-row-id=\"{id}\"", html, StringComparison.Ordinal);
        Assert.Contains("provider timed out", html, StringComparison.Ordinal);

        using (var refused = await RetryAsync(client, id, "provider is back"))
        {
            Assert.Contains(Pages.Operations.IndexModel.StepUpRequired, WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        Assert.Equal("Dead", await PostgresFixture.ScalarAsync<string>(services.AppConnectionString, $"SELECT status FROM jobs WHERE id = {id}"));
        cookies.Add(factory.Origin, new Cookie(PasskeyStepUp.CookieName, factory.Services.GetRequiredService<PasskeyStepUp>().Mint(account)) { Secure = true, Path = "/" });

        using (var noReason = await RetryAsync(client, id, " "))
        {
            Assert.Contains("Give a reason", WebUtility.HtmlDecode(await noReason.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        using (var retried = await RetryAsync(client, id, "provider is back"))
        {
            Assert.Contains("queued to run again", WebUtility.HtmlDecode(await retried.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        Assert.Equal("Pending/0", await PostgresFixture.ScalarAsync<string>(services.AppConnectionString, $"SELECT status || '/' || attempts FROM jobs WHERE id = {id}"));
        Assert.Equal($"operator:{account:D}", await PostgresFixture.ScalarAsync<string>(services.AppConnectionString,
            $"SELECT actor FROM ledger_entries WHERE entry_type = 'queue.retried' AND subject_id = 'jobs:{id}'"));
        Assert.DoesNotContain($"data-row-id=\"{id}\"", await client.GetStringAsync(_page, Ct), StringComparison.Ordinal);

        // Don't leave a runnable row for another test's worker.
        await PostgresFixture.ScalarAsync<int>(services.Postgres.SuperuserConnectionString, $"WITH d AS (DELETE FROM jobs WHERE id = {id} RETURNING 1) SELECT count(*)::int FROM d");
    }

    [Fact]
    public async Task Newly_listed_titles_are_considered_once_for_the_random_sample()
    {
        await using var factory = new AuthWebFactory(services);
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, Core.Catalog.PriceAmount.Usd(500));
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        using var scope = factory.Services.CreateScope();
        var reviews = scope.ServiceProvider.GetRequiredService<OperatorReviews>();

        Assert.True(await reviews.SampleTitlesAsync(10_000, Ct) >= 1);
        Assert.Equal(0, await reviews.SampleTitlesAsync(10_000, Ct));
        var item = Assert.Single(await reviews.ListAsync(Ct), i => i.Kind == ReviewKind.TitleSample && i.Key == titleId.ToString("D"));
        Assert.Contains(ReviewAction.Approve, item.Actions);

        await reviews.ResolveAsync(ReviewKind.TitleSample, titleId.ToString("D"), ReviewAction.Approve, "operator:test", "matches the standards", Ct);
        Assert.DoesNotContain(await reviews.ListAsync(Ct), i => i.Kind == ReviewKind.TitleSample && i.Key == titleId.ToString("D"));
        await Assert.ThrowsAsync<ReviewRefusedException>(() => reviews.ResolveAsync(ReviewKind.TitleSample, titleId.ToString("D"), ReviewAction.Approve, "operator:test", "again", Ct));
    }

    [Fact]
    public async Task A_flagged_title_name_is_cleared_or_rejected_by_an_operator()
    {
        await using var factory = new AuthWebFactory(services);
        var seeded = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, Core.Catalog.PriceAmount.Usd(500));
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, seeded);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Infrastructure.FreesideDbContext>();
        var title = db.Titles.Single(t => t.Id == titleId);
        await scope.ServiceProvider.GetRequiredService<Core.Persistence.IUnitOfWork>().ExecuteAsync(
            ct => scope.ServiceProvider.GetRequiredService<Core.Ledger.ILedgerWriter>().AppendAsync(
                Infrastructure.Catalog.TitleCuration.Entry(title, Infrastructure.Catalog.TitleCuration.Flagged, Infrastructure.Catalog.TitleCuration.Normalize(title.Name), "system", "name close to another", "c", DateTimeOffset.UtcNow), ct),
            Ct);
        var reviews = scope.ServiceProvider.GetRequiredService<OperatorReviews>();

        var item = Assert.Single(await reviews.ListAsync(Ct), i => i.Kind == ReviewKind.TitleName && i.Key == titleId.ToString("D"));
        Assert.Equal([ReviewAction.Approve, ReviewAction.Reject], item.Actions);
        await reviews.ResolveAsync(ReviewKind.TitleName, item.Key, ReviewAction.Reject, "operator:test", "Too close to an existing game.", Ct);

        Assert.DoesNotContain(await reviews.ListAsync(Ct), i => i.Kind == ReviewKind.TitleName && i.Key == item.Key);
        Assert.Equal("operator:test", await PostgresFixture.ScalarAsync<string>(
            services.AppConnectionString,
            $"SELECT actor FROM ledger_entries WHERE subject_id = '{titleId:D}' AND entry_type = '{Infrastructure.Catalog.TitleCuration.Rejected}'"));
    }

    // The operator list comes from configuration; the account only exists once the test signs in.
    private static void MakeOperator(AuthWebFactory factory, Guid account) =>
        factory.Services.GetRequiredService<IOptionsMonitor<OperatorOptions>>().CurrentValue.AccountIds.Add(account);

    private static async Task AddPasskeyAsync(AuthWebFactory factory, Guid account)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<FreesideUser>>();
        var user = await users.FindByIdAsync(account.ToString("D")) ?? throw new InvalidOperationException("No user.");
        var passkey = new UserPasskeyInfo(Guid.NewGuid().ToByteArray(), [1, 2, 3], DateTimeOffset.UtcNow, 0, ["internal"], true, false, false, [1], [1]);
        Assert.True((await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded);
    }

    private static async Task<HttpResponseMessage> RetryAsync(HttpClient client, long id, string reason)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri("/account", UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Queue"] = "jobs",
            ["RowId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Reason"] = reason,
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(new Uri("/operator?handler=Retry", UriKind.Relative), form, Ct);
    }

    private static async Task<HttpResponseMessage> ResolveAsync(HttpClient client, ReviewKind kind, string key, ReviewAction action, string reason)
    {
        // Any page with a form will do: the token is per session, and the queue may have no forms.
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri("/account", UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Kind"] = kind.ToString(),
            ["Key"] = key,
            ["ReviewAction"] = action.ToString(),
            ["Reason"] = reason,
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(new Uri("/operator?handler=Resolve", UriKind.Relative), form, Ct);
    }
}
