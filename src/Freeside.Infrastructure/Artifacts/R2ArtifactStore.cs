using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Freeside.Core.Artifacts;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Artifacts;

/// <summary>
/// Build downloads from Cloudflare R2 through its S3 API (#101, ADR 0004): a presigned GET for one
/// object, HTTPS, expiring in minutes. R2 serves Range requests on it, so downloads resume. The
/// credentials only sign; they never leave the server, and the bucket is private.
/// </summary>
internal sealed class R2ArtifactStore : IArtifactStore, IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly ArtifactOptions.R2Settings _settings;

    public R2ArtifactStore(IOptions<ArtifactOptions> options)
    {
        _settings = options.Value.R2;
        var http = new Uri(_settings.Endpoint!).Scheme == Uri.UriSchemeHttp;
        _client = new AmazonS3Client(
            new BasicAWSCredentials(_settings.AccessKeyId, _settings.SecretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = _settings.Endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "auto",
                UseHttp = http,
            });
    }

    public async Task<Uri> GetDownloadUrlAsync(ArtifactRef artifact, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _settings.Bucket,
            Key = artifact.Key,
            Verb = HttpVerb.GET,
            // The SDK signs X-Amz-Date with its own clock and derives X-Amz-Expires from this, so
            // this must be on that clock too, not a TimeProvider.
            Expires = DateTime.UtcNow + lifetime,
            Protocol = _settings.AllowHttp && new Uri(_settings.Endpoint!).Scheme == Uri.UriSchemeHttp ? Protocol.HTTP : Protocol.HTTPS,
        };
        request.ResponseHeaderOverrides.ContentDisposition = ContentDisposition(artifact.FileName);
        request.ResponseHeaderOverrides.ContentType = "application/octet-stream";
        return new Uri(await _client.GetPreSignedURLAsync(request).ConfigureAwait(false));
    }

    public void Dispose() => _client.Dispose();

    /// <summary><c>attachment</c> with an ASCII fallback name and the exact name in RFC 5987 form.</summary>
    internal static string ContentDisposition(string fileName)
    {
        var ascii = new string([.. fileName.Select(c => c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_')]);
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }
}
