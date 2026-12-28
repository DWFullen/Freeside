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
    private readonly IAmazonS3 _client;
    private readonly ArtifactOptions.R2Settings _settings;

    public R2ArtifactStore(IOptions<ArtifactOptions> options)
        : this(CreateClient(options.Value.R2), options.Value.R2)
    {
    }

    internal R2ArtifactStore(IAmazonS3 client, ArtifactOptions.R2Settings settings)
    {
        _client = client;
        _settings = settings;
    }

    private static AmazonS3Client CreateClient(ArtifactOptions.R2Settings settings) =>
        new(
            new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = settings.Endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "auto",
                UseHttp = new Uri(settings.Endpoint!).Scheme == Uri.UriSchemeHttp,
            });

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

    public async Task<Stream?> OpenReadAsync(string sha256, CancellationToken cancellationToken = default)
    {
        if (!Core.Catalog.Build.IsSha256(sha256))
        {
            return null;
        }

        try
        {
            var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _settings.Bucket, Key = ArtifactRef.KeyFor(sha256) }, cancellationToken).ConfigureAwait(false);
            return new OwnedStream(response.ResponseStream, response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public void Dispose() => _client.Dispose();

    /// <summary>The response body, disposing the response with it.</summary>
    private sealed class OwnedStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary><c>attachment</c> with an ASCII fallback name and the exact name in RFC 5987 form.</summary>
    internal static string ContentDisposition(string fileName)
    {
        var ascii = new string([.. fileName.Select(c => c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_')]);
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }
}
