using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Freeside.Core.Artifacts;
using Freeside.Infrastructure.Artifacts;

namespace Freeside.Infrastructure.Tests.Artifacts;

/// <summary>
/// Promotion's R2 writes (#108), against an in-memory S3 that keeps R2's rules: a multipart
/// object appears only on completion, and <c>If-None-Match: *</c> refuses a key that exists.
/// The real bucket is exercised in UAT; nothing here needs credentials.
/// </summary>
public sealed class R2ArtifactPublisherTests
{
    private const int _part = 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Parts_stream_and_the_object_appears_only_on_a_conditional_complete()
    {
        var s3 = S3.Create();
        using var publisher = new R2ArtifactPublisher((IAmazonS3)s3, "builds", _part);
        var content = RandomNumberGenerator.GetBytes((_part * 2) + 7);
        var sha = Sha(content);

        var result = await publisher.PublishAsync(sha, content.Length, new MemoryStream(content), Ct);

        Assert.Equal(PublishOutcome.Published, result.Outcome);
        Assert.Equal(content, s3.Objects[$"sha256/{sha}"]);
        Assert.Equal(3, s3.PartsUploaded);
        Assert.Equal(["*"], s3.CompleteConditions);
        Assert.True(await publisher.ExistsAsync(sha, content.Length, Ct));
        Assert.False(await publisher.ExistsAsync(sha, content.Length + 1, Ct));
    }

    [Fact]
    public async Task Bytes_that_dont_match_are_aborted_and_never_visible()
    {
        var s3 = S3.Create();
        using var publisher = new R2ArtifactPublisher((IAmazonS3)s3, "builds", _part);
        var content = RandomNumberGenerator.GetBytes(_part + 1);
        var sha = Sha(content);
        content[0] ^= 1;

        var result = await publisher.PublishAsync(sha, content.Length, new MemoryStream(content), Ct);

        Assert.Equal(PublishOutcome.HashMismatch, result.Outcome);
        Assert.Empty(s3.Objects);
        Assert.Empty(s3.CompleteConditions);
        Assert.Equal(1, s3.Aborted);
    }

    [Fact]
    public async Task An_existing_object_is_reused_and_a_race_is_refused_by_the_condition()
    {
        var s3 = S3.Create();
        using var publisher = new R2ArtifactPublisher((IAmazonS3)s3, "builds", _part);
        var content = RandomNumberGenerator.GetBytes(100);
        var sha = Sha(content);
        s3.Objects[$"sha256/{sha}"] = content;

        Assert.Equal(PublishOutcome.AlreadyPresent, (await publisher.PublishAsync(sha, content.Length, new MemoryStream(content), Ct)).Outcome);
        Assert.Equal(0, s3.PartsUploaded);

        // Another worker completes the same object between our check and our completion.
        s3.Objects.Clear();
        s3.BeforeComplete = () => s3.Objects[$"sha256/{sha}"] = content;
        Assert.Equal(PublishOutcome.AlreadyPresent, (await publisher.PublishAsync(sha, content.Length, new MemoryStream(content), Ct)).Outcome);
        Assert.Same(content, s3.Objects[$"sha256/{sha}"]);
        Assert.Equal(1, s3.Aborted);
    }

    [Fact]
    public async Task Only_content_addresses_are_written()
    {
        using var publisher = new R2ArtifactPublisher((IAmazonS3)S3.Create(), "builds", _part);

        await Assert.ThrowsAsync<ArgumentException>(() => publisher.PublishAsync("../index.html", 1, new MemoryStream([1]), Ct));
    }

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>The few S3 calls promotion makes, with R2's conditional-write behavior.</summary>
    public class S3 : DispatchProxy
    {
        private readonly Dictionary<string, SortedDictionary<int, byte[]>> _uploads = [];

        public Dictionary<string, byte[]> Objects { get; } = [];

        public List<string?> CompleteConditions { get; } = [];

        public int PartsUploaded { get; private set; }

        public int Aborted { get; private set; }

        public Action? BeforeComplete { get; set; }

        public static S3 Create() => (S3)(object)Create<IAmazonS3, S3>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name, args is { Length: > 0 } ? args[0] : null)
            {
                case ("GetObjectMetadataAsync", GetObjectMetadataRequest head):
                    return Objects.TryGetValue(head.Key, out var found)
                        ? Task.FromResult(new GetObjectMetadataResponse { ContentLength = found.Length })
                        : Task.FromException<GetObjectMetadataResponse>(Error(HttpStatusCode.NotFound));
                case ("GetObjectAsync", GetObjectRequest get):
                    return Objects.TryGetValue(get.Key, out var body)
                        ? Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream(body), ContentLength = body.Length })
                        : Task.FromException<GetObjectResponse>(Error(HttpStatusCode.NotFound));
                case ("InitiateMultipartUploadAsync", InitiateMultipartUploadRequest start):
                    var id = Guid.NewGuid().ToString("N");
                    _uploads[id] = [];
                    return Task.FromResult(new InitiateMultipartUploadResponse { UploadId = id, Key = start.Key });
                case ("UploadPartAsync", UploadPartRequest part):
                    using (var copy = new MemoryStream())
                    {
                        part.InputStream.CopyTo(copy);
                        _uploads[part.UploadId][part.PartNumber!.Value] = copy.ToArray();
                    }

                    PartsUploaded++;
                    return Task.FromResult(new UploadPartResponse { ETag = $"\"{part.PartNumber}\"" });
                case ("CompleteMultipartUploadAsync", CompleteMultipartUploadRequest complete):
                    BeforeComplete?.Invoke();
                    CompleteConditions.Add(complete.IfNoneMatch);
                    if (complete.IfNoneMatch == "*" && Objects.ContainsKey(complete.Key))
                    {
                        return Task.FromException<CompleteMultipartUploadResponse>(Error(HttpStatusCode.PreconditionFailed));
                    }

                    Objects[complete.Key] = [.. _uploads[complete.UploadId].Values.SelectMany(b => b)];
                    _uploads.Remove(complete.UploadId);
                    return Task.FromResult(new CompleteMultipartUploadResponse());
                case ("AbortMultipartUploadAsync", AbortMultipartUploadRequest abort):
                    _uploads.Remove(abort.UploadId);
                    Aborted++;
                    return Task.FromResult(new AbortMultipartUploadResponse());
                case ("Dispose", _):
                    return null;
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }

        private static AmazonS3Exception Error(HttpStatusCode status) => new(status.ToString()) { StatusCode = status };
    }
}
