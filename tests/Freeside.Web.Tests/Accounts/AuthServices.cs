using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Freeside.Infrastructure.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Freeside.Web.Tests.Accounts;

/// <summary>
/// What sign-in needs, once per test run: Postgres (migrated, app role), Mailpit, and the real
/// worker host delivering the outbox to Mailpit over SMTP. Each test uses its own addresses.
/// </summary>
public sealed partial class AuthServices : IAsyncLifetime
{
    /// <summary>Same image and digest as mailpit in tools/regtest/compose.yml.</summary>
    public const string MailpitImage = "axllent/mailpit:v1.35.1@sha256:1f1a10999bb1ff72519f4d2693b1e08d878dd90f3beeb6abb5ecf1889f960721";

    private static readonly TimeSpan _emailTimeout = TimeSpan.FromSeconds(20);

    private readonly IContainer _mailpit = new ContainerBuilder(MailpitImage)
        .WithPortBinding(1025, assignRandomHostPort: true)
        .WithPortBinding(8025, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(8025).ForPath("/livez")))
        .Build();

    private IHost? _worker;
    private HttpClient? _mailpitApi;

    public PostgresFixture Postgres { get; } = new();

    public string AppConnectionString => Postgres.AppConnectionString;

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(Postgres.InitializeAsync().AsTask(), _mailpit.StartAsync());
        _mailpitApi = new HttpClient { BaseAddress = new Uri($"http://{_mailpit.Hostname}:{_mailpit.GetMappedPublicPort(8025)}/") };

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bitcoin:Network"] = "regtest",
            ["Database:ConnectionString"] = AppConnectionString,
            ["Database:Authentication"] = "Password",
            ["Email:From"] = "Freeside <no-reply@freeside.test>",
            ["Email:Smtp:Host"] = _mailpit.Hostname,
            ["Email:Smtp:Port"] = _mailpit.GetMappedPublicPort(1025).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Email:Smtp:UseTls"] = "false",
            ["WorkQueues:PollInterval"] = "00:00:00.100",
            ["Logging:LogLevel:Default"] = "Warning",
        });
        Worker.WorkerServices.Configure(builder.Services, builder.Configuration);
        _worker = builder.Build();
        await _worker.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_worker is not null)
        {
            await _worker.StopAsync();
            _worker.Dispose();
        }

        _mailpitApi?.Dispose();
        await _mailpit.DisposeAsync();
        await Postgres.DisposeAsync();
    }

    /// <summary>A fresh address, so tests sharing the stack don't see each other's mail.</summary>
    public static string NewEmail() => $"buyer-{Guid.NewGuid():N}@example.test";

    /// <summary>The login links Mailpit received for <paramref name="to"/>, oldest first.</summary>
    public async Task<List<string>> LinksSentToAsync(string to, CancellationToken cancellationToken)
    {
        var api = _mailpitApi ?? throw new InvalidOperationException("Not initialized.");
        var search = await api.GetFromJsonAsync<SearchResult>(
            $"api/v1/search?query={Uri.EscapeDataString($"to:\"{to}\"")}", cancellationToken);
        var links = new List<string>();
        foreach (var summary in (search?.Messages ?? []).OrderBy(m => m.Created))
        {
            var message = await api.GetFromJsonAsync<Message>($"api/v1/message/{summary.Id}", cancellationToken);
            links.AddRange(LinkPattern().Matches(message?.Text ?? "").Select(match => match.Value));
        }

        return links;
    }

    /// <summary>Waits until Mailpit holds a message to <paramref name="to"/> with <paramref name="subject"/>, and returns its text.</summary>
    public async Task<string> WaitForSubjectAsync(string to, string subject, CancellationToken cancellationToken)
    {
        var api = _mailpitApi ?? throw new InvalidOperationException("Not initialized.");
        var deadline = DateTimeOffset.UtcNow + _emailTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var search = await api.GetFromJsonAsync<SearchResult>(
                $"api/v1/search?query={Uri.EscapeDataString($"to:\"{to}\"")}", cancellationToken);
            if ((search?.Messages ?? []).FirstOrDefault(m => m.Subject == subject) is { } found)
            {
                return (await api.GetFromJsonAsync<Message>($"api/v1/message/{found.Id}", cancellationToken))?.Text ?? "";
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new TimeoutException($"No \"{subject}\" reached {to} within {_emailTimeout}.");
    }

    /// <summary>Waits for the <paramref name="count"/>th login link to <paramref name="to"/>.</summary>
    public async Task<string> WaitForLinkAsync(string to, CancellationToken cancellationToken, int count = 1)
    {
        var deadline = DateTimeOffset.UtcNow + _emailTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var links = await LinksSentToAsync(to, cancellationToken);
            if (links.Count >= count)
            {
                return links[count - 1];
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new TimeoutException($"No login link reached {to} within {_emailTimeout}.");
    }

    [GeneratedRegex(@"https?://[^\s]+/account/login/confirm\?token=[A-Za-z0-9_-]+")]
    private static partial Regex LinkPattern();

    private sealed record SearchResult([property: JsonPropertyName("messages")] List<MessageSummary>? Messages);

    private sealed record MessageSummary(
        [property: JsonPropertyName("ID")] string Id,
        [property: JsonPropertyName("Created")] DateTimeOffset Created,
        [property: JsonPropertyName("Subject")] string? Subject = null);

    private sealed record Message([property: JsonPropertyName("Text")] string? Text);
}

[CollectionDefinition(nameof(AuthServicesGroup))]
public sealed class AuthServicesGroup : ICollectionFixture<AuthServices>;
