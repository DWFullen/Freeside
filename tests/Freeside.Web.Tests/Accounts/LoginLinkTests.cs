using System.Net;
using System.Text.RegularExpressions;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Accounts;

namespace Freeside.Web.Tests.Accounts;

/// <summary>
/// Email login links end to end: the web host writes the link and the outbox row, the real worker
/// sends it over SMTP to Mailpit, and the test follows the link from the email (docs/plans/phase-0.md, PR 7).
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed partial class LoginLinkTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_login_link_signs_in_once_and_creates_the_account()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var email = AuthServices.NewEmail();

        await RequestLinkAsync(client, email);
        var link = await services.WaitForLinkAsync(email, Ct);
        Assert.StartsWith("https://localhost/account/login/confirm?token=", link, StringComparison.Ordinal);

        using (var signedIn = await ConfirmAsync(client, link))
        {
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
            Assert.Equal("/account", signedIn.Headers.Location?.OriginalString);
            Assert.Contains(SetCookies(signedIn), c => c.StartsWith(AuthenticationSetup.SessionCookie + "=", StringComparison.Ordinal));
        }

        using (var account = await client.GetAsync(new Uri("/account", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, account.StatusCode);
            Assert.Contains(email, await account.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // The same link again, from a fresh browser: refused, and no session.
        using var other = factory.CreateClient();
        using var reused = await ConfirmAsync(other, link);
        Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
        Assert.DoesNotContain(SetCookies(reused), c => c.StartsWith(AuthenticationSetup.SessionCookie + "=", StringComparison.Ordinal));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM users WHERE email = '{email}'"));
    }

    [Fact]
    public async Task Opening_the_link_does_not_use_it_up()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var email = AuthServices.NewEmail();
        await RequestLinkAsync(client, email);
        var link = await services.WaitForLinkAsync(email, Ct);

        // What a mail scanner does: follow the link, more than once.
        for (var i = 0; i < 3; i++)
        {
            using var scanned = await client.GetAsync(new Uri(link), Ct);
            Assert.Equal(HttpStatusCode.OK, scanned.StatusCode);
            Assert.DoesNotContain(SetCookies(scanned), c => c.StartsWith(AuthenticationSetup.SessionCookie + "=", StringComparison.Ordinal));
        }

        using var signedIn = await ConfirmAsync(client, link);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
    }

    [Fact]
    public async Task An_expired_link_fails()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var factory = new AuthWebFactory(services) { Clock = clock };
        using var client = factory.CreateClient();
        var email = AuthServices.NewEmail();
        await RequestLinkAsync(client, email);
        var link = await services.WaitForLinkAsync(email, Ct);

        clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        using var expired = await ConfirmAsync(client, link);

        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Contains("expired or has already been used", await expired.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM users WHERE email = '{email}'"));
    }

    [Fact]
    public async Task A_made_up_token_fails()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();

        using var response = await ConfirmAsync(client, "https://localhost/account/login/confirm?token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_response_is_the_same_for_an_existing_account_and_an_unknown_address()
    {
        await using var factory = new AuthWebFactory(services);
        var known = AuthServices.NewEmail();
        using (var setup = factory.CreateClient())
        {
            await RequestLinkAsync(setup, known);
            using var created = await ConfirmAsync(setup, await services.WaitForLinkAsync(known, Ct));
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        }

        var responses = new List<string>();
        foreach (var email in new[] { known, AuthServices.NewEmail() })
        {
            using var client = factory.CreateClient();
            using var response = await PostEmailAsync(client, email);
            using var sent = await client.GetAsync(response.Headers.Location, Ct);
            responses.Add($"{(int)response.StatusCode} {response.Headers.Location} {(int)sent.StatusCode} {await sent.Content.ReadAsStringAsync(Ct)}");
        }

        Assert.Equal(responses[0], responses[1]);
        Assert.Contains("302 /account/login/sent 200", responses[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Links_per_address_are_limited_without_saying_so()
    {
        await using var factory = new AuthWebFactory(services, new() { ["Auth:LoginLinks:PerEmailLimit"] = "2" });
        using var client = factory.CreateClient();
        var email = AuthServices.NewEmail();

        for (var i = 0; i < 3; i++)
        {
            using var response = await PostEmailAsync(client, email);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/account/login/sent", response.Headers.Location?.OriginalString);
        }

        Assert.Equal(2L, await ScalarAsync<long>($"SELECT count(*) FROM login_links WHERE email = '{email}'"));
    }

    [Fact]
    public async Task Sign_in_posts_are_rate_limited_per_client()
    {
        await using var factory = new AuthWebFactory(services, new() { ["Auth:RateLimit:PermitLimit"] = "2" });
        using var client = factory.CreateClient();

        for (var i = 0; i < 2; i++)
        {
            using var allowed = await PostEmailAsync(client, AuthServices.NewEmail());
            Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        }

        using var limited = await PostEmailAsync(client, AuthServices.NewEmail());
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        // Viewing pages isn't limited.
        using var page = await client.GetAsync(new Uri("/account/login", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-address")]
    [InlineData("a@example.test, b@example.test")]
    public async Task An_invalid_address_is_refused_and_nothing_is_sent(string email)
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();

        using var response = await PostEmailAsync(client, email);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_outbox_holds_neither_the_token_nor_the_address()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var email = AuthServices.NewEmail();
        var before = await ScalarAsync<long>("SELECT coalesce(max(id), 0) FROM outbox_messages");

        await RequestLinkAsync(client, email);
        var link = await services.WaitForLinkAsync(email, Ct);
        var token = link[(link.IndexOf("token=", StringComparison.Ordinal) + "token=".Length)..];

        var payload = await ScalarAsync<string>($"SELECT payload::text FROM outbox_messages WHERE id > {before} AND message_type = 'email.login-link' ORDER BY id LIMIT 1");
        Assert.DoesNotContain(token, payload, StringComparison.Ordinal);
        Assert.DoesNotContain(email, payload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_account_page_needs_a_session()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/account", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/account/login", response.Headers.Location?.AbsolutePath);
    }

    internal static async Task RequestLinkAsync(HttpClient client, string email)
    {
        using var response = await PostEmailAsync(client, email);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    internal static async Task<HttpResponseMessage> PostEmailAsync(HttpClient client, string email)
    {
        var token = await AntiforgeryTokenAsync(client, new Uri("/account/login", UriKind.Relative));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = email,
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(new Uri("/account/login?handler=Email", UriKind.Relative), form, Ct);
    }

    /// <summary>What a person does: open the link (GET shows a button), then press it (POST).</summary>
    internal static async Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string link)
    {
        var uri = new Uri(link);
        var token = await AntiforgeryTokenAsync(client, uri);
        var linkToken = uri.Query["?token=".Length..];
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Token"] = linkToken,
            ["__RequestVerificationToken"] = token,
        });
        return await client.PostAsync(new Uri(uri.AbsolutePath, UriKind.Relative), form, Ct);
    }

    internal static async Task<string> AntiforgeryTokenAsync(HttpClient client, Uri page)
    {
        using var response = await client.GetAsync(page, Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);
        return AntiforgeryField().Match(html) is { Success: true } match
            ? match.Groups[1].Value
            : throw new InvalidOperationException($"No antiforgery token on {page}: {(int)response.StatusCode}.");
    }

    internal static IEnumerable<string> SetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];

    private Task<T> ScalarAsync<T>(string sql) => PostgresFixture.ScalarAsync<T>(services.Postgres.SuperuserConnectionString, sql);

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryField();
}
