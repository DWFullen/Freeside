using System.Net;
using System.Web;
using Freeside.Core.Bitcoin;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Uploads;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Uploads;

/// <summary>
/// The quarantine store against Azurite (#104): the grant is write-only, for one blob, and
/// expires; blocks resume; buyers (or anyone without the server's credential) can't read.
/// </summary>
[Collection(nameof(AzuriteStorage))]
public sealed class AzureQuarantineStoreTests(AzuriteFixture azurite)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HttpClient _http = new();

    private AzureQuarantineStore Store(TimeProvider? time = null) =>
        new(Options.Create(new UploadOptions { Adapter = UploadOptions.AzureAdapter, Azure = new() { ConnectionString = azurite.ConnectionString, Container = "quarantine" } }), time ?? TimeProvider.System);

    [Fact]
    public async Task The_grant_is_write_only_for_one_blob_and_expires_in_minutes()
    {
        var target = await Store().GrantWriteAsync("uploads/one", TimeSpan.FromMinutes(30), Ct);

        var query = HttpUtility.ParseQueryString(target.BlobUrl.Query);
        Assert.Equal("w", query["sp"]);
        Assert.Equal("b", query["sr"]);
        Assert.EndsWith("/quarantine/uploads/one", target.BlobUrl.AbsolutePath, StringComparison.Ordinal);
        var expires = DateTimeOffset.Parse(query["se"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(31));
        Assert.InRange(Math.Abs(target.ExpiresAt.ToUnixTimeSeconds() - expires.ToUnixTimeSeconds()), 0, 1);
    }

    [Fact]
    public async Task An_interrupted_upload_resumes_from_the_blocks_already_there()
    {
        var store = Store();
        var blob = "uploads/" + Guid.NewGuid().ToString("N");
        var content = RandomBytes(3 * 1024 + 100);
        var target = await store.GrantWriteAsync(blob, TimeSpan.FromMinutes(10), Ct);

        // Two of four blocks, then the "connection drops".
        await PutAsync(target, 0, content[..1024]);
        await PutAsync(target, 2, content[2048..3072]);

        var present = await store.UncommittedBlocksAsync(blob, Ct);
        Assert.Equal([BlockIds.For(0), BlockIds.For(2)], present.Keys.Order(StringComparer.Ordinal));
        Assert.All(present.Values, size => Assert.Equal(1024, size));

        var again = await store.GrantWriteAsync(blob, TimeSpan.FromMinutes(10), Ct);
        await PutAsync(again, 1, content[1024..2048]);
        await PutAsync(again, 3, content[3072..]);
        var size = await store.CommitAsync(blob, [.. Enumerable.Range(0, 4).Select(BlockIds.For)], Ct);

        Assert.Equal(content.Length, size);
        await using var read = await store.OpenReadAsync(blob, Ct);
        using var copy = new MemoryStream();
        await read.CopyToAsync(copy, Ct);
        Assert.Equal(content, copy.ToArray());
        Assert.Empty(await store.UncommittedBlocksAsync(blob, Ct));
    }

    [Fact]
    public async Task Nothing_in_quarantine_can_be_read_without_the_servers_credential()
    {
        var store = Store();
        var blob = "uploads/" + Guid.NewGuid().ToString("N");
        var target = await store.GrantWriteAsync(blob, TimeSpan.FromMinutes(10), Ct);
        await PutAsync(target, 0, RandomBytes(100));
        await store.CommitAsync(blob, [BlockIds.For(0)], Ct);

        // With the write grant: no read, no block list, no commit of a new list.
        using var read = await _http.GetAsync(target.BlobUrl, Ct);
        using var list = await _http.GetAsync(new Uri(target.BlobUrl + "&comp=blocklist&blocklisttype=all"), Ct);
        using var anonymous = await _http.GetAsync(new Uri(target.BlobUrl.GetLeftPart(UriPartial.Path)), Ct);
        using var other = await _http.PutAsync(new Uri(target.BlobUrl.ToString().Replace(blob, "uploads/other", StringComparison.Ordinal) + "&comp=block&blockid=" + Uri.EscapeDataString(BlockIds.For(0))), new ByteArrayContent([1]), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.True(anonymous.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, anonymous.StatusCode.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
    }

    [Fact]
    public async Task The_server_writes_a_whole_blob_once_and_never_over_another()
    {
        var store = Store();
        var blob = "media/" + Guid.NewGuid().ToString("N");
        var content = RandomBytes(5000);

        await store.WriteAsync(blob, new MemoryStream(content), Ct);
        await using (var read = await store.OpenReadAsync(blob, Ct))
        {
            using var copy = new MemoryStream();
            await read.CopyToAsync(copy, Ct);
            Assert.Equal(content, copy.ToArray());
        }

        await Assert.ThrowsAsync<Azure.RequestFailedException>(() => store.WriteAsync(blob, new MemoryStream(RandomBytes(10)), Ct));
    }

    [Fact]
    public async Task An_expired_grant_is_refused()
    {
        var past = new FixedClock(DateTimeOffset.UtcNow.AddHours(-2));
        var target = await Store(past).GrantWriteAsync("uploads/expired", TimeSpan.FromMinutes(30), Ct);

        using var response = await _http.PutAsync(new Uri(target.BlobUrl + "&comp=block&blockid=" + Uri.EscapeDataString(BlockIds.For(0))), new ByteArrayContent([1, 2, 3]), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("regtest", null)]
    [InlineData("mainnet", "only on regtest")]
    public void An_account_key_is_refused_outside_regtest(string network, string? failure)
    {
        var validator = new UploadOptionsValidator(Options.Create(new BitcoinOptions { Network = network }));
        var result = validator.Validate(null, new UploadOptions { Adapter = UploadOptions.AzureAdapter, Scanner = UploadOptions.DefenderScanner, Azure = new() { ConnectionString = azurite.ConnectionString } });

        if (failure is null)
        {
            Assert.True(result.Succeeded, result.FailureMessage);
        }
        else
        {
            Assert.Contains(failure, result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Production_needs_an_https_endpoint_and_short_grants()
    {
        var validator = new UploadOptionsValidator(Options.Create(new BitcoinOptions { Network = "mainnet" }));

        Assert.True(validator.Validate(null, new UploadOptions { Adapter = UploadOptions.AzureAdapter, Scanner = UploadOptions.DefenderScanner, Azure = new() { ServiceUri = "https://acct.blob.core.windows.net" } }).Succeeded);
        Assert.Contains("https", validator.Validate(null, new UploadOptions { Adapter = UploadOptions.AzureAdapter, Azure = new() { ServiceUri = "http://acct.blob.core.windows.net" } }).FailureMessage, StringComparison.Ordinal);
        Assert.Contains("Nothing is promoted unscanned", validator.Validate(null, new UploadOptions { Adapter = UploadOptions.AzureAdapter, Azure = new() { ServiceUri = "https://acct.blob.core.windows.net" } }).FailureMessage, StringComparison.Ordinal);
        Assert.Contains("50 GB", validator.Validate(null, new UploadOptions { Adapter = UploadOptions.AzureAdapter, Scanner = UploadOptions.DefenderScanner, MaxFileBytes = UploadOptions.DefenderMaxBytes + 1, MaxVersionBytes = 4 * UploadOptions.DefenderMaxBytes, Azure = new() { ServiceUri = "https://acct.blob.core.windows.net" } }).FailureMessage, StringComparison.Ordinal);
        Assert.Contains("1 hour", validator.Validate(null, new UploadOptions { GrantLifetime = TimeSpan.FromHours(2) }).FailureMessage, StringComparison.Ordinal);
    }

    private static async Task PutAsync(UploadTarget target, int index, byte[] bytes)
    {
        using var content = new ByteArrayContent(bytes);
        using var response = await _http.PutAsync(new Uri(target.BlobUrl + "&comp=block&blockid=" + Uri.EscapeDataString(BlockIds.For(index))), content, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    internal static byte[] RandomBytes(int length) => System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
