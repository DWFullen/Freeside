using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Freeside.Core.Artifacts;
using Freeside.Core.Catalog;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Artifacts;

/// <summary>
/// Promotion's write side on Cloudflare R2 (#108, ADR 0004), with the worker's write token
/// (PLACEHOLDER(r2-s3-write-credentials)). A multipart upload to <c>sha256/{hex}</c> hashes the
/// parts as they stream and completes only if the whole matched, with <c>If-None-Match: *</c>, so
/// nothing is visible under the key until the bytes are proven and an existing object is never
/// overwritten (R2 conditional operations). A mismatch or failure aborts the upload. The bucket
/// lock on <c>sha256/</c> backs this up.
/// </summary>
internal sealed class R2ArtifactPublisher : IArtifactPublisher, IDisposable
{
    /// <summary>R2 allows 10,000 parts; 32 MiB parts cover the 50 GB file cap with room to spare.</summary>
    internal const int PartSize = 32 * 1024 * 1024;

    private readonly IAmazonS3 _client;
    private readonly string _bucket;
    private readonly int _partSize;

    public R2ArtifactPublisher(IOptions<ArtifactOptions> options)
        : this(CreateClient(options.Value.R2), options.Value.R2.Bucket!, PartSize)
    {
    }

    internal R2ArtifactPublisher(IAmazonS3 client, string bucket, int partSize)
    {
        _client = client;
        _bucket = bucket;
        _partSize = partSize;
    }

    public async Task<bool> ExistsAsync(string sha256, long size, CancellationToken cancellationToken = default)
    {
        try
        {
            var head = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = KeyFor(sha256) }, cancellationToken).ConfigureAwait(false);
            return head.ContentLength == size;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<PublishResult> PublishAsync(string sha256, long size, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var key = KeyFor(sha256);
        if (await ExistsAsync(sha256, size, cancellationToken).ConfigureAwait(false))
        {
            return new PublishResult(PublishOutcome.AlreadyPresent);
        }

        var started = await _client.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = _bucket, Key = key, ContentType = "application/octet-stream" },
            cancellationToken).ConfigureAwait(false);
        var completed = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var parts = new List<PartETag>();
            var buffer = new byte[_partSize];
            long total = 0;
            while (true)
            {
                var filled = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                if (filled == 0)
                {
                    break;
                }

                hash.AppendData(buffer.AsSpan(0, filled));
                total += filled;
                using var part = new MemoryStream(buffer, 0, filled, writable: false);
                var uploaded = await _client.UploadPartAsync(
                    new UploadPartRequest { BucketName = _bucket, Key = key, UploadId = started.UploadId, PartNumber = parts.Count + 1, InputStream = part, PartSize = filled },
                    cancellationToken).ConfigureAwait(false);
                parts.Add(new PartETag(parts.Count + 1, uploaded.ETag));
            }

            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (total != size || !string.Equals(actual, sha256, StringComparison.Ordinal))
            {
                return new PublishResult(PublishOutcome.HashMismatch, $"read {total} bytes with SHA-256 {actual}");
            }

            try
            {
                await _client.CompleteMultipartUploadAsync(
                    new CompleteMultipartUploadRequest { BucketName = _bucket, Key = key, UploadId = started.UploadId, PartETags = parts, IfNoneMatch = "*" },
                    cancellationToken).ConfigureAwait(false);
                completed = true;
                return new PublishResult(PublishOutcome.Published);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                return new PublishResult(PublishOutcome.AlreadyPresent);
            }
        }
        finally
        {
            if (!completed)
            {
                try
                {
                    await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _bucket, Key = key, UploadId = started.UploadId }, CancellationToken.None).ConfigureAwait(false);
                }
                catch (AmazonS3Exception)
                {
                    // An abandoned multipart upload is never visible; the bucket's lifecycle rule clears it.
                }
            }
        }
    }

    public void Dispose() => _client.Dispose();

    private static string KeyFor(string sha256) =>
        Build.IsSha256(sha256) ? ArtifactRef.KeyFor(sha256) : throw new ArgumentException("An artifact is addressed by its SHA-256, in lowercase hex.", nameof(sha256));

    private static AmazonS3Client CreateClient(ArtifactOptions.R2Settings settings) =>
        new(
            new BasicAWSCredentials(settings.WriteAccessKeyId, settings.WriteSecretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = settings.Endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "auto",
                UseHttp = settings.AllowHttp && new Uri(settings.Endpoint!).Scheme == Uri.UriSchemeHttp,
            });
}
