using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Freeside.Core.Catalog;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;

namespace Freeside.Web.Tests.Uploads;

/// <summary>
/// The upload page and the regtest fake quarantine (#104): the same calls the page's script
/// makes, start to commit, plus what the write grant refuses.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class BuildUploadPageTests(AuthServices services)
{
    private const string _page = "/developer/builds";
    private const int _block = 1024 * 1024;

    private static readonly Dictionary<string, string?> _settings = new()
    {
        ["Uploads:Adapter"] = "Fake",
        ["Uploads:Scanner"] = "Fake",
        ["Uploads:BlockSize"] = _block.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Uploads:MaxFileBytes"] = "1073741824",
        ["Uploads:FakeRoot"] = Path.Combine(Path.GetTempPath(), "freeside-quarantine-tests"),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_uploads_in_blocks_resumes_and_commits()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var developerId = await SignedIn.DeveloperAsync(services, accountId);
        var titleId = await SeedTitleAsync(developerId);
        var content = System.Security.Cryptography.RandomNumberGenerator.GetBytes(_block + 5);
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri(_page, UriKind.Relative));

        var started = await CallAsync(client, token, HttpMethod.Post, "Start", null, new { titleId, os = "Linux", version = "1.0", fileName = "game.tar.gz", size = content.Length });
        Assert.Equal("Pending", started.GetProperty("state").GetString());
        Assert.Equal(2, started.GetProperty("blockCount").GetInt32());
        var id = started.GetProperty("id").GetGuid();
        var url = started.GetProperty("url").GetString()!;
        Assert.StartsWith("/uploads/fake/", url, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Created, await PutAsync(client, url, 0, content[.._block]));
        var status = await CallAsync(client, token, HttpMethod.Get, "Status", id, null);
        Assert.Equal([BlockIds.For(0)], status.GetProperty("uploadedBlocks").EnumerateArray().Select(b => b.GetString()));

        Assert.Equal(HttpStatusCode.Created, await PutAsync(client, status.GetProperty("url").GetString()!, 1, content[_block..]));
        var done = await CallAsync(client, token, HttpMethod.Post, "Complete", id, null);
        Assert.Equal("Uploaded", done.GetProperty("state").GetString());

        var html = await client.GetStringAsync(new Uri(_page, UriKind.Relative), Ct);
        Assert.Contains("game.tar.gz", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_grant_only_takes_blocks_and_a_forged_one_is_refused()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var titleId = await SeedTitleAsync(await SignedIn.DeveloperAsync(services, accountId));
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri(_page, UriKind.Relative));
        var started = await CallAsync(client, token, HttpMethod.Post, "Start", null, new { titleId, os = "Windows", version = "1.0", fileName = "setup.exe", size = 10 });
        var url = started.GetProperty("url").GetString()!;

        using var read = await client.GetAsync(new Uri(url, UriKind.Relative), Ct);
        using var whole = await client.PutAsync(new Uri(url, UriKind.Relative), new ByteArrayContent([1]), Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, whole.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await PutAsync(client, "/uploads/fake/forged", 0, [1]));
    }

    [Fact]
    public async Task The_json_handlers_need_the_antiforgery_token()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        await SignedIn.DeveloperAsync(services, await SignedIn.AccountAsync(services, client));

        using var response = await client.PostAsJsonAsync(new Uri($"{_page}?handler=Start", UriKind.Relative), new { size = 1 }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("error", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_manifest_handlers_refuse_an_upload_that_isnt_hashed_and_oversized_events()
    {
        await using var factory = new AuthWebFactory(services, _settings);
        using var client = factory.CreateClient();
        var accountId = await SignedIn.AccountAsync(services, client);
        var titleId = await SeedTitleAsync(await SignedIn.DeveloperAsync(services, accountId));
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, new Uri(_page, UriKind.Relative));
        var started = await CallAsync(client, token, HttpMethod.Post, "Start", null, new { titleId, os = "Linux", version = "1.0", fileName = "game.tar.gz", size = 10 });
        var id = started.GetProperty("id").GetGuid();

        var (templateStatus, templateBody) = await SendAsync(client, token, HttpMethod.Get, $"ManifestTemplate&id={id}", null);
        Assert.Equal(HttpStatusCode.BadRequest, templateStatus);
        Assert.Contains("isn't waiting for a signed manifest", templateBody, StringComparison.Ordinal);

        var (bigStatus, bigBody) = await SendAsync(client, token, HttpMethod.Post, $"Manifest&id={id}", new string('x', 20_000));
        Assert.Equal(HttpStatusCode.BadRequest, bigStatus);
        Assert.Contains("too large", bigBody, StringComparison.Ordinal);

        var (status, body) = await SendAsync(client, token, HttpMethod.Post, $"Manifest&id={id}", "{}");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("isn't waiting for a signed manifest", body, StringComparison.Ordinal);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, string token, HttpMethod method, string handler, string? body)
    {
        using var request = new HttpRequestMessage(method, new Uri($"{_page}?handler={handler}", UriKind.Relative));
        request.Headers.Add("RequestVerificationToken", token);
        if (body is not null)
        {
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<JsonElement> CallAsync(HttpClient client, string token, HttpMethod method, string handler, Guid? id, object? body)
    {
        using var request = new HttpRequestMessage(method, new Uri($"{_page}?handler={handler}{(id is { } value ? $"&id={value}" : "")}", UriKind.Relative));
        request.Headers.Add("RequestVerificationToken", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await client.SendAsync(request, Ct);
        var json = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, json);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static async Task<HttpStatusCode> PutAsync(HttpClient client, string url, int index, byte[] bytes)
    {
        using var content = new ByteArrayContent(bytes);
        using var response = await client.PutAsync(new Uri($"{url}?comp=block&blockid={Uri.EscapeDataString(BlockIds.For(index))}", UriKind.Relative), content, Ct);
        return response.StatusCode;
    }

    private async Task<Guid> SeedTitleAsync(Guid developerId)
    {
        await using var db = PostgresFixture.CreateContext(services.Postgres.AppConnectionString);
        var title = new Title(Guid.NewGuid(), developerId, "game-" + Guid.NewGuid().ToString("N")[..8], "Upload Game", DateTimeOffset.UtcNow);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return title.Id;
    }
}
