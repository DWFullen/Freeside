using System.Net;
using System.Text.RegularExpressions;
using Freeside.Infrastructure.Tests;

namespace Freeside.Web.Tests.Accounts;

/// <summary>Deleting your own account from the browser (#127; privacy.md §4).</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed partial class AccountDeletionPageTests(AuthServices services)
{
    private static readonly Uri _page = new("/account/delete", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_email_only_account_confirms_by_emailed_link_and_is_deleted()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var email = await EmailOfAsync(accountId);

        Assert.Contains("data-testid=\"delete-link\"", await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Contains("data-testid=\"send-link\"", await client.GetStringAsync(_page, Ct), StringComparison.Ordinal);

        // Not confirmed yet: nothing happens.
        using (var early = await PostAsync(client, _page, "Delete", ("Confirm", "delete my account")))
        {
            Assert.Contains("Open the link we emailed you first", await early.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var sent = await PostAsync(client, _page, "SendLink"))
        {
            Assert.Contains("data-testid=\"link-sent\"", await sent.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        var text = await services.WaitForSubjectAsync(email!, "Confirm deleting your Freeside account", Ct);
        var link = new Uri(DeleteLink().Match(text).Value);
        var confirmPage = new Uri(link.PathAndQuery, UriKind.Relative);
        Assert.Contains("data-testid=\"delete-account\"", await client.GetStringAsync(confirmPage, Ct), StringComparison.Ordinal);
        var token = Uri.UnescapeDataString(link.Query["?token=".Length..]);

        using (var wrong = await PostAsync(client, confirmPage, "Delete", ("Token", token), ("Confirm", "yes")))
        {
            Assert.Contains("to confirm", WebUtility.HtmlDecode(await wrong.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
            Assert.Equal(email, await EmailOfAsync(accountId));
        }

        using (var deleted = await PostAsync(client, confirmPage, "Delete", ("Token", token), ("Confirm", "Delete my account")))
        {
            Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
            Assert.Equal("/account/deleted", deleted.Headers.Location!.OriginalString);
        }

        Assert.Null(await EmailOfAsync(accountId));
        await services.WaitForSubjectAsync(email!, "Your Freeside account was deleted", Ct);
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString,
            $"SELECT count(*) FROM ledger_entries WHERE entry_type = 'account.deleted' AND subject_id = '{accountId:D}'"));

        // Signed out, and the old address no longer reaches the account.
        using var after = await client.GetAsync(new Uri("/account", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
    }

    [Fact]
    public async Task A_link_for_another_account_does_not_confirm()
    {
        await using var factory = new AuthWebFactory(services);
        using var owner = factory.CreateClient();
        var ownerId = await SignedIn.AccountAsync(services, owner);
        var email = await EmailOfAsync(ownerId);
        using (await PostAsync(owner, _page, "SendLink"))
        {
        }

        var link = new Uri(DeleteLink().Match(await services.WaitForSubjectAsync(email!, "Confirm deleting your Freeside account", Ct)).Value);
        using var other = factory.CreateClient();
        await SignedIn.AccountAsync(services, other);
        var token = Uri.UnescapeDataString(link.Query["?token=".Length..]);

        Assert.DoesNotContain("data-testid=\"delete-account\"", await other.GetStringAsync(new Uri(link.PathAndQuery, UriKind.Relative), Ct), StringComparison.Ordinal);
        using (await PostAsync(other, new Uri(link.PathAndQuery, UriKind.Relative), "Delete", ("Token", token), ("Confirm", "delete my account")))
        {
        }

        Assert.Equal(email, await EmailOfAsync(ownerId));
    }

    [Fact]
    public async Task A_developer_account_is_sent_to_support()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        await SignedIn.DeveloperAsync(services, accountId);

        var page = await client.GetStringAsync(_page, Ct);
        Assert.Contains("data-testid=\"blocked\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"send-link\"", page, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"https?://\S+/account/delete\?token=\S+")]
    private static partial Regex DeleteLink();

    private async Task<string?> EmailOfAsync(Guid accountId) =>
        await PostgresFixture.ScalarAsync<object>(services.Postgres.SuperuserConnectionString, $"SELECT email FROM users WHERE id = '{accountId}'") as string;

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Uri page, string handler, params (string Key, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, page);
        using var form = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)).Append(new("__RequestVerificationToken", token)));
        var path = page.OriginalString.Split('?')[0];
        return await client.PostAsync(new Uri($"{path}?handler={handler}", UriKind.Relative), form, Ct);
    }
}
