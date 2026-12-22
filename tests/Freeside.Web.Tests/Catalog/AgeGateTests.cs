using System.Net;
using Freeside.Infrastructure.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Freeside.Web.Catalog;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Catalog;

/// <summary>The self-attestation age gate (#73; D15): no ID, saved on the account or in an encrypted cookie.</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class AgeGateTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Confirming_saves_it_on_the_account_and_returns_to_a_local_page_only()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);

        using (var unconfirmed = await PostAsync(client, "/library"))
        {
            Assert.Equal(HttpStatusCode.OK, unconfirmed.StatusCode);
            Assert.Contains("Tick the box", await unconfirmed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(0L, await AttestedAsync(account));

        using (var confirmed = await PostAsync(client, "/library", ("Confirm", "true")))
        {
            Assert.Equal(HttpStatusCode.Redirect, confirmed.StatusCode);
            Assert.Equal("/library", confirmed.Headers.Location!.OriginalString);
            var cookie = Assert.Single(confirmed.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AgeGate.CookieName + "=", StringComparison.Ordinal));
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(1L, await AttestedAsync(account));

        using var away = await PostAsync(client, "https://evil.example/", ("Confirm", "true"));
        Assert.Equal("/", away.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_guest_is_remembered_by_cookie_and_a_forged_cookie_counts_for_nothing()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        using var confirmed = await PostAsync(client, "/", ("Confirm", "true"));
        var value = confirmed.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(AgeGate.CookieName + "=", StringComparison.Ordinal)).Split(';')[0][(AgeGate.CookieName.Length + 1)..];

        using var scope = factory.Services.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<AgeGate>();
        Assert.True(await gate.IsAttestedAsync(Context(scope.ServiceProvider, value)));
        Assert.False(await gate.IsAttestedAsync(Context(scope.ServiceProvider, "forged")));
        Assert.False(await gate.IsAttestedAsync(Context(scope.ServiceProvider, null)));
    }

    private static DefaultHttpContext Context(IServiceProvider services, string? cookie)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        if (cookie is not null)
        {
            context.Request.Headers.Cookie = $"{AgeGate.CookieName}={cookie}";
        }

        return context;
    }

    private Task<long> AttestedAsync(Guid account) =>
        PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, $"SELECT count(*) FROM users WHERE id = '{account}' AND age_attested_at IS NOT NULL");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string returnUrl, params (string Name, string Value)[] fields)
    {
        var page = new Uri(AgeGate.GatePath(returnUrl), UriKind.Relative);
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, page);
        var values = fields.ToDictionary(f => f.Name, f => f.Value);
        values["__RequestVerificationToken"] = token;
        values["ReturnUrl"] = returnUrl;
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(page, form, Ct);
    }
}
