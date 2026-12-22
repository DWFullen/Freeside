using System.Net;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Tests;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Accounts;

/// <summary>
/// Buyer account settings (#82; project.md §3.3): the last authenticator is protected, a single
/// one gets a standing prompt, an email is added only through a link opened by the same account,
/// and every change is emailed.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class AccountSettingsTests(AuthServices services)
{
    private static readonly Uri _account = new("/account", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_email_only_account_is_prompted_everywhere_and_cannot_remove_its_only_way_in()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);

        var account = await client.GetStringAsync(_account, Ct);
        Assert.Contains("data-testid=\"add-second\"", account, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove email", account, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"second-authenticator-prompt\"", await client.GetStringAsync(new Uri("/library", UriKind.Relative), Ct), StringComparison.Ordinal);

        using var removed = await PostAsync(client, "RemoveEmail");
        Assert.Equal(HttpStatusCode.BadRequest, removed.StatusCode);
    }

    [Fact]
    public async Task With_a_passkey_the_email_can_go_and_the_old_address_is_told_but_the_last_passkey_stays()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var email = await EmailOfAsync(accountId);
        await AddPasskeyAsync(factory, accountId);

        var page = await client.GetStringAsync(_account, Ct);
        Assert.DoesNotContain("data-testid=\"add-second\"", page, StringComparison.Ordinal);

        // The operator setup (step 13) copies this into OPERATOR_ACCOUNT_IDS_<ENV>.
        Assert.Contains($"<code data-testid=\"account-id\">{accountId:D}</code>", page, StringComparison.Ordinal);

        using (var removed = await PostAsync(client, "RemoveEmail"))
        {
            Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        }

        Assert.Null(await EmailOfAsync(accountId));
        await services.WaitForSubjectAsync(email!, "This address was removed from a Freeside account", Ct);

        // Now the passkey is the only way in.
        page = await client.GetStringAsync(_account, Ct);
        Assert.Contains("data-testid=\"add-second\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain(">Remove</button>", page, StringComparison.Ordinal);
        using var refused = await PostAsync(client, "RemovePasskey", ("PasskeyId", "AQID"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(1L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, $"SELECT count(*) FROM user_passkeys WHERE user_id = '{accountId}'"));
    }

    [Fact]
    public async Task An_email_is_added_only_by_the_account_that_asked_signed_in()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var old = await EmailOfAsync(accountId);
        var added = AuthServices.NewEmail();

        using (var asked = await PostAsync(client, "AddEmail", ("NewEmail", added)))
        {
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
            Assert.Contains($"We sent a link to {added}", WebUtility.HtmlDecode(await asked.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        var text = await services.WaitForSubjectAsync(added, "Confirm your email for Freeside", Ct);
        var link = await services.WaitForLinkAsync(added, Ct);
        Assert.Contains("asked to add this address", text, StringComparison.Ordinal);

        // Another browser, or someone else signed in: refused, and the link still works afterwards.
        using var stranger = factory.CreateClient();
        using (var refused = await LoginLinkTests.ConfirmAsync(stranger, link))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using var other = factory.CreateClient();
        await SignedIn.AccountAsync(services, other);
        using (var refused = await LoginLinkTests.ConfirmAsync(other, link))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        Assert.Equal(old, await EmailOfAsync(accountId));
        using (var confirmed = await LoginLinkTests.ConfirmAsync(client, link))
        {
            Assert.Equal(HttpStatusCode.Redirect, confirmed.StatusCode);
        }

        Assert.Equal(added, await EmailOfAsync(accountId));
        await services.WaitForSubjectAsync(added, "This address was added to your Freeside account", Ct);
        await services.WaitForSubjectAsync(old!, "This address was removed from a Freeside account", Ct);
        Assert.Contains(added, await client.GetStringAsync(_account, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_address_another_account_uses_is_not_taken_over()
    {
        await using var factory = new AuthWebFactory(services);
        using var first = factory.CreateClient();
        var firstId = await SignedIn.AccountAsync(services, first);
        var taken = await EmailOfAsync(firstId);
        using var second = factory.CreateClient();
        var secondId = await SignedIn.AccountAsync(services, second);

        using (await PostAsync(second, "AddEmail", ("NewEmail", taken!)))
        {
        }

        var link = await services.WaitForLinkAsync(taken!, Ct, count: 2);
        using var conflict = await LoginLinkTests.ConfirmAsync(second, link);

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(taken, await EmailOfAsync(firstId));
        Assert.NotEqual(taken, await EmailOfAsync(secondId));
    }

    private static async Task AddPasskeyAsync(AuthWebFactory factory, Guid accountId)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<FreesideUser>>();
        var user = await users.FindByIdAsync(accountId.ToString());
        var result = await users.AddOrUpdatePasskeyAsync(user!, new UserPasskeyInfo(
            [1, 2, 3, 4], [5, 6, 7], DateTimeOffset.UtcNow, 0, ["internal"], true, false, false, [8], [9]));
        Assert.True(result.Succeeded);
    }

    private async Task<string?> EmailOfAsync(Guid accountId) =>
        await PostgresFixture.ScalarAsync<object>(services.Postgres.SuperuserConnectionString, $"SELECT email FROM users WHERE id = '{accountId}'") as string;

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, params (string Key, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, _account);
        using var form = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)).Append(new("__RequestVerificationToken", token)));
        return await client.PostAsync(new Uri($"/account?handler={handler}", UriKind.Relative), form, Ct);
    }
}
