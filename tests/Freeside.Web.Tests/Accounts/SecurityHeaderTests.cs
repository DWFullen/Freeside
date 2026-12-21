using System.Net;
using Freeside.Web.Accounts;

namespace Freeside.Web.Tests.Accounts;

/// <summary>Headers and cookies (docs/plans/phase-0.md, PR 7; AGENTS.md §4.10, §7.3).</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class SecurityHeaderTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/")]
    [InlineData("/account/login")]
    [InlineData("/account/login/confirm?token=x")]
    public async Task Pages_send_the_security_headers(string path)
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var csp = Header(response, "Content-Security-Policy");
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("object-src 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.Ordinal);
        Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", Header(response, "X-Frame-Options"));
    }

    [Fact]
    public async Task Pages_have_no_inline_script()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync(new Uri("/account/login", UriKind.Relative), Ct);

        Assert.Contains("<script src=\"/js/passkeys.js\"></script>", html, StringComparison.Ordinal);
        Assert.Equal(1, html.Split("<script", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain(" onclick=", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Hsts_is_sent_outside_development()
    {
        await using var production = new AuthWebFactory(services, environment: "Production");
        using var client = production.CreateClient();

        using var response = await client.GetAsync(new Uri("/account/login", UriKind.Relative), Ct);

        Assert.Equal("max-age=31536000; includeSubDomains", Header(response, "Strict-Transport-Security"));
    }

    [Fact]
    public async Task Hsts_is_not_sent_in_development()
    {
        await using var development = new AuthWebFactory(services, environment: "Development");
        using var client = development.CreateClient();

        using var response = await client.GetAsync(new Uri("/account/login", UriKind.Relative), Ct);

        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task Cookies_are_host_only_secure_and_http_only()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var email = AuthServices.NewEmail();

        using var login = await client.GetAsync(new Uri("/account/login", UriKind.Relative), Ct);
        await LoginLinkTests.RequestLinkAsync(client, email);
        using var signedIn = await LoginLinkTests.ConfirmAsync(client, await services.WaitForLinkAsync(email, Ct));

        var cookies = LoginLinkTests.SetCookies(login).Concat(LoginLinkTests.SetCookies(signedIn)).ToList();
        Assert.Contains(cookies, c => c.StartsWith(AuthenticationSetup.AntiforgeryCookie + "=", StringComparison.Ordinal));
        Assert.Contains(cookies, c => c.StartsWith(AuthenticationSetup.SessionCookie + "=", StringComparison.Ordinal));
        Assert.All(cookies, cookie =>
        {
            var attributes = cookie.ToLowerInvariant();
            Assert.StartsWith("__host-", attributes, StringComparison.Ordinal);
            Assert.Contains("; secure", attributes, StringComparison.Ordinal);
            Assert.Contains("; httponly", attributes, StringComparison.Ordinal);
            Assert.Contains("; path=/", attributes, StringComparison.Ordinal);
            Assert.DoesNotContain("domain=", attributes, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_post_without_an_antiforgery_token_is_refused()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["Email"] = AuthServices.NewEmail() });

        using var response = await client.PostAsync(new Uri("/account/login?handler=Email", UriKind.Relative), form, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(", ", values)
            : throw new Xunit.Sdk.XunitException($"Missing header {name}.");
}
