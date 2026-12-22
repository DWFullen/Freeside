using System.Net;
using Freeside.Infrastructure.Onboarding;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Onboarding;

/// <summary>The developer application page (#75).</summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class ApplyPageTests(AuthServices services)
{
    private static readonly Uri _page = new("/developer/apply", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_applicant_with_a_passkey_goes_from_application_to_developer_dashboard()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        await PasskeyAsync(account);
        var slug = "dev-" + Guid.NewGuid().ToString("N")[..12];

        using (var saved = await PostAsync(client, "Save", ("DisplayName", "Neon Studio"), ("Slug", slug), ("Site", "studio.example.test")))
        {
            var html = await saved.Content.ReadAsStringAsync(Ct);
            Assert.Contains("data-testid=\"site-line\"", html, StringComparison.Ordinal);
            Assert.Contains(SiteVerifier.Prefix, html, StringComparison.Ordinal);
        }

        // The site fetch itself is covered by DeveloperApplicationsTests; here the check has passed.
        await PostgresFixture.ScalarAsync<int>(services.Postgres.SuperuserConnectionString,
            $"UPDATE developer_applications SET site_verified_at = now() WHERE account_id = '{account}' RETURNING 1");
        using (await PostAsync(client, "Agree", ("AgreementVersion", DeveloperAgreement.CurrentVersion)))
        {
        }

        using var submitted = await PostAsync(client, "Submit");

        Assert.Equal(HttpStatusCode.Redirect, submitted.StatusCode);
        Assert.Equal("/developer", submitted.Headers.Location?.OriginalString);
        Assert.Contains($"/{slug}", await client.GetStringAsync(new Uri("/developer", UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Contains("Your developer dashboard", await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_passkey_the_page_says_so_and_submitting_is_refused()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var account = await SignedIn.AccountAsync(services, client);
        using (await PostAsync(client, "Save", ("DisplayName", "Studio"), ("Slug", "dev-" + Guid.NewGuid().ToString("N")[..12]), ("Site", "studio.example")))
        {
        }

        await PostgresFixture.ScalarAsync<int>(services.Postgres.SuperuserConnectionString,
            $"UPDATE developer_applications SET site_verified_at = now() WHERE account_id = '{account}' RETURNING 1");
        using (await PostAsync(client, "Agree", ("AgreementVersion", DeveloperAgreement.CurrentVersion)))
        {
        }

        Assert.Contains("Add a passkey on your account page", await client.GetStringAsync(_page, Ct), StringComparison.Ordinal);
        using var submitted = await PostAsync(client, "Submit");
        Assert.Contains("Add a passkey to your account first.", WebUtility.HtmlDecode(await submitted.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        Assert.Equal(0L, await PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, $"SELECT count(*) FROM developers WHERE account_id = '{account}'"));
    }

    // A browser ceremony can't run here; the row is what Identity stores after one.
    private async Task PasskeyAsync(Guid account)
    {
        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        db.Set<Microsoft.AspNetCore.Identity.IdentityUserPasskey<Guid>>().Add(new Microsoft.AspNetCore.Identity.IdentityUserPasskey<Guid>
        {
            UserId = account,
            CredentialId = Guid.NewGuid().ToByteArray(),
            Data = new Microsoft.AspNetCore.Identity.IdentityPasskeyData { PublicKey = [1, 2, 3], CreatedAt = DateTimeOffset.UtcNow, Transports = [], AttestationObject = [], ClientDataJson = [], Name = "test" },
        });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, _page);
        var values = fields.ToDictionary(f => f.Name, f => f.Value);
        values["__RequestVerificationToken"] = token;
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(new Uri($"/developer/apply?handler={handler}", UriKind.Relative), form, Ct);
    }
}
