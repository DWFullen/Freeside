using System.Net;
using System.Net.Sockets;
using Microsoft.Playwright;

namespace Freeside.Web.Tests.Accounts;

/// <summary>
/// Passkeys in a real browser: Chromium with a virtual WebAuthn authenticator, against the web host
/// on Kestrel at http://localhost (a secure context, so WebAuthn works without TLS). Needs Chromium
/// for Playwright: CI installs it; locally, either run playwright.ps1 install chromium or set
/// PLAYWRIGHT_CHROMIUM_EXECUTABLE (README, "Build and test").
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class PasskeyBrowserTests(AuthServices services)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Register_a_passkey_then_sign_in_with_it()
    {
        await using var factory = new AuthWebFactory(services, kestrelPort: FreePort());
        factory.StartServer();
        var origin = factory.Origin.GetLeftPart(UriPartial.Authority);
        var email = AuthServices.NewEmail();

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = Environment.GetEnvironmentVariable("PLAYWRIGHT_CHROMIUM_EXECUTABLE") is { Length: > 0 } path ? path : null,
        });
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var cdp = await context.NewCDPSessionAsync(page);
        await cdp.SendAsync("WebAuthn.enable");
        var authenticator = await cdp.SendAsync("WebAuthn.addVirtualAuthenticator", new Dictionary<string, object>
        {
            ["options"] = new Dictionary<string, object>
            {
                ["protocol"] = "ctap2",
                ["transport"] = "internal",
                ["hasResidentKey"] = true,
                ["hasUserVerification"] = true,
                ["isUserVerified"] = true,
                ["automaticPresenceSimulation"] = true,
            },
        });
        var authenticatorId = authenticator!.Value.GetProperty("authenticatorId").GetString()!;

        // Sign up with an email link, as a new buyer would.
        await page.GotoAsync($"{origin}/account/login");
        await page.FillAsync("#email", email);
        await page.ClickAsync("text=Email me a sign-in link");
        await page.WaitForURLAsync($"{origin}/account/login/sent");
        await page.GotoAsync(await services.WaitForLinkAsync(email, Ct));
        await page.ClickAsync("button:has-text('Sign in')");
        await page.WaitForURLAsync($"{origin}/account");
        Assert.Equal(email, await page.TextContentAsync("[data-testid=email]"));

        // Add a passkey.
        await page.ClickAsync("text=Add a passkey");
        await page.WaitForSelectorAsync("[data-testid=passkeys] li");
        var credentials = await cdp.SendAsync("WebAuthn.getCredentials", new Dictionary<string, object> { ["authenticatorId"] = authenticatorId });
        var credential = Assert.Single(credentials!.Value.GetProperty("credentials").EnumerateArray());
        Assert.True(credential.GetProperty("isResidentCredential").GetBoolean());
        Assert.Equal("localhost", credential.GetProperty("rpId").GetString());

        // Sign out, then back in with the passkey alone.
        await page.ClickAsync("text=Sign out");
        await page.WaitForURLAsync($"{origin}/");
        await page.GotoAsync($"{origin}/account/login");
        await page.ClickAsync("text=Sign in with a passkey");
        await page.WaitForURLAsync($"{origin}/account");
        Assert.Equal(email, await page.TextContentAsync("[data-testid=email]"));

        // The email hears about both (#82; project.md §3.3), and the prompt for a second way in is gone.
        await services.WaitForSubjectAsync(email, "A passkey was added to your Freeside account", Ct);
        var notice = await services.WaitForSubjectAsync(email, "New sign-in to your Freeside account", Ct);
        Assert.Contains("signed in to with a passkey", notice, StringComparison.Ordinal);
        Assert.Equal(0, await page.Locator("[data-testid=add-second]").CountAsync());
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}
