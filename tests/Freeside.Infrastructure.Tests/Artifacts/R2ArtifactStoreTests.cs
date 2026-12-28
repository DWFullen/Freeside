using Freeside.Core.Artifacts;
using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Artifacts;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Artifacts;

/// <summary>
/// The R2 presigned URL (#101, ADR 0004): one object at its content address, HTTPS, expiring in
/// minutes, saved as an attachment under the build's name. Signing is offline, so no bucket is needed.
/// </summary>
public sealed class R2ArtifactStoreTests
{
    private const string _sha = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    private static ArtifactOptions Options(string endpoint = "https://acct.r2.cloudflarestorage.com", bool allowHttp = false) => new()
    {
        Adapter = ArtifactOptions.R2Adapter,
        R2 = new()
        {
            Endpoint = endpoint,
            Bucket = "builds",
            AccessKeyId = "test-access-key",
            SecretAccessKey = "test-secret-key",
            AllowHttp = allowHttp,
        },
    };

    [Fact]
    public async Task The_url_names_one_object_over_https_and_expires_in_minutes()
    {
        using var store = new R2ArtifactStore(Microsoft.Extensions.Options.Options.Create(Options()));

        var url = await store.GetDownloadUrlAsync(new ArtifactRef(_sha, "Gamé 1.0.zip"), TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        Assert.Equal(Uri.UriSchemeHttps, url.Scheme);
        Assert.Equal("acct.r2.cloudflarestorage.com", url.Host);
        Assert.Equal($"/builds/sha256/{_sha}", url.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        Assert.InRange(int.Parse(query["X-Amz-Expires"]!, System.Globalization.CultureInfo.InvariantCulture), 298, 300);
        Assert.NotNull(query["X-Amz-Signature"]);
        Assert.Matches("^test-access-key/[0-9]{8}/auto/s3/aws4_request$", query["X-Amz-Credential"]);
        Assert.Equal("attachment; filename=\"Gam_ 1.0.zip\"; filename*=UTF-8''Gam%C3%A9%201.0.zip", query["response-content-disposition"]);
        Assert.DoesNotContain("test-secret-key", url.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Published_media_are_read_back_by_content_address_and_a_missing_object_is_null()
    {
        var s3 = R2ArtifactPublisherTests.S3.Create();
        s3.Objects[$"sha256/{_sha}"] = [1, 2, 3];
        using var store = new R2ArtifactStore((Amazon.S3.IAmazonS3)s3, Options().R2);

        await using (var read = await store.OpenReadAsync(_sha, TestContext.Current.CancellationToken))
        {
            using var copy = new MemoryStream();
            await read!.CopyToAsync(copy, TestContext.Current.CancellationToken);
            Assert.Equal([1, 2, 3], copy.ToArray());
        }

        Assert.Null(await store.OpenReadAsync(new string('0', 64), TestContext.Current.CancellationToken));
        Assert.Null(await store.OpenReadAsync("../secrets", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("http://acct.r2.cloudflarestorage.com", false, "regtest", "https URL")]
    [InlineData("http://127.0.0.1:9000", true, "mainnet", "only on regtest")]
    [InlineData("https://acct.r2.cloudflarestorage.com", false, "mainnet", null)]
    public void Options_refuse_plain_http_except_on_regtest(string endpoint, bool allowHttp, string network, string? failure)
    {
        var validator = new ArtifactOptionsValidator(Microsoft.Extensions.Options.Options.Create(new BitcoinOptions { Network = network }));

        var result = validator.Validate(null, Options(endpoint, allowHttp));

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
    public void Options_keep_url_lifetimes_short()
    {
        var validator = new ArtifactOptionsValidator(Microsoft.Extensions.Options.Options.Create(new BitcoinOptions { Network = "mainnet" }));
        var options = Options();
        options.UrlLifetime = TimeSpan.FromHours(1);

        Assert.Contains("15 minutes", validator.Validate(null, options).FailureMessage, StringComparison.Ordinal);
    }
}
