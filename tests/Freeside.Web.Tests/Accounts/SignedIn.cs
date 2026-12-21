using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Tests;

namespace Freeside.Web.Tests.Accounts;

/// <summary>A browser session signed in through a real email link, for tests of signed-in pages.</summary>
internal static class SignedIn
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Signs a new account in on <paramref name="client"/> and returns the account's ID.</summary>
    public static async Task<Guid> AccountAsync(AuthServices services, HttpClient client)
    {
        var email = AuthServices.NewEmail();
        await LoginLinkTests.RequestLinkAsync(client, email);
        using var confirmed = await LoginLinkTests.ConfirmAsync(client, await services.WaitForLinkAsync(email, Ct));
        Assert.Equal(HttpStatusCode.Redirect, confirmed.StatusCode);
        return await PostgresFixture.ScalarAsync<Guid>(services.Postgres.SuperuserConnectionString, $"SELECT id FROM users WHERE email = '{email}'");
    }

    /// <summary>Makes the account a developer, and returns the developer's ID.</summary>
    public static async Task<Guid> DeveloperAsync(AuthServices services, Guid accountId)
    {
        await using var db = PostgresFixture.CreateContext(services.AppConnectionString);
        var developer = new Developer(Guid.NewGuid(), accountId, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", DateTimeOffset.UtcNow);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);
        return developer.Id;
    }
}

/// <summary>The web host with a signed-in developer's browser.</summary>
internal sealed class DeveloperSession : IAsyncDisposable
{
    private DeveloperSession(AuthWebFactory factory, HttpClient client, Guid accountId, Guid developerId)
    {
        Factory = factory;
        Client = client;
        AccountId = accountId;
        DeveloperId = developerId;
    }

    public AuthWebFactory Factory { get; }

    public HttpClient Client { get; }

    public Guid AccountId { get; }

    public Guid DeveloperId { get; }

    public static async Task<DeveloperSession> StartAsync(AuthServices services)
    {
        var factory = new AuthWebFactory(services);
        var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        return new DeveloperSession(factory, client, accountId, await SignedIn.DeveloperAsync(services, accountId));
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
    }
}
