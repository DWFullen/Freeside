using System.Text.Json;
using Freeside.Core.Artifacts;
using Freeside.Core.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Artifacts;

/// <summary>
/// PLACEHOLDER(r2-s3-credentials) stand-in, regtest only: artifacts are files under
/// <c>Artifacts:FakeRoot/sha256/{hex}</c>, and the "presigned URL" is <c>/artifacts/fake/{token}</c>
/// on the web host, where the token is an encrypted, expiring reference to one file. Like R2 it
/// serves Range requests and nothing but the one object.
/// </summary>
public sealed class FakeArtifactStore(IOptions<ArtifactOptions> options, IDataProtectionProvider dataProtection) : IArtifactStore, IArtifactPublisher, IFakeService
{
    public const string PathPrefix = "/artifacts/fake/";

    private const string _purpose = "Freeside.Artifacts.FakeUrl.v1";

    public string Root => options.Value.FakeRoot ?? Path.Combine(Path.GetTempPath(), "freeside-artifacts");

    public Task<Uri> GetDownloadUrlAsync(ArtifactRef artifact, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var token = Protector().Protect(JsonSerializer.Serialize(new Token(artifact.Sha256, artifact.FileName)), lifetime);
        return Task.FromResult(new Uri(PathPrefix + token, UriKind.Relative));
    }

    /// <summary>The file a token names, or null if it's expired, forged or missing.</summary>
    public (string Path, string FileName)? Resolve(string token)
    {
        try
        {
            var value = JsonSerializer.Deserialize<Token>(Protector().Unprotect(token));
            if (value is null)
            {
                return null;
            }

            var artifact = new ArtifactRef(value.Sha256, value.FileName);
            var path = System.IO.Path.Combine(Root, "sha256", artifact.Sha256);
            return File.Exists(path) ? (path, artifact.FileName) : null;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Puts an artifact in place, as promotion (#108) will on R2.</summary>
    public async Task<string> AddAsync(byte[] content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
        var folder = System.IO.Path.Combine(Root, "sha256");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(System.IO.Path.Combine(folder, sha), content, cancellationToken).ConfigureAwait(false);
        return sha;
    }

    public Task<Stream?> OpenReadAsync(string sha256, CancellationToken cancellationToken = default)
    {
        if (!Freeside.Core.Catalog.Build.IsSha256(sha256))
        {
            return Task.FromResult<Stream?>(null);
        }

        var path = PathFor(sha256);
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    public Task<bool> ExistsAsync(string sha256, long size, CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(PathFor(sha256));
        return Task.FromResult(file.Exists && file.Length == size);
    }

    /// <summary>
    /// Like R2's conditional multipart upload: the bytes go to a temporary file while they're
    /// hashed, and only a match is moved to <c>sha256/{hex}</c>, without overwriting. The file is
    /// then read-only, standing in for the bucket lock.
    /// </summary>
    public async Task<PublishResult> PublishAsync(string sha256, long size, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = PathFor(sha256);
        if (File.Exists(path))
        {
            return new PublishResult(PublishOutcome.AlreadyPresent);
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            long written = 0;
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer.AsSpan(0, read));
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    written += read;
                }
            }

            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (written != size || !string.Equals(actual, sha256, StringComparison.Ordinal))
            {
                return new PublishResult(PublishOutcome.HashMismatch, $"read {written} bytes with SHA-256 {actual}");
            }

            try
            {
                File.Move(temp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                return new PublishResult(PublishOutcome.AlreadyPresent);
            }

            File.SetAttributes(path, FileAttributes.ReadOnly);
            return new PublishResult(PublishOutcome.Published);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private string PathFor(string sha256) =>
        Freeside.Core.Catalog.Build.IsSha256(sha256)
            ? System.IO.Path.Combine(Root, "sha256", sha256)
            : throw new ArgumentException("An artifact is addressed by its SHA-256, in lowercase hex.", nameof(sha256));

    private ITimeLimitedDataProtector Protector() => dataProtection.CreateProtector(_purpose).ToTimeLimitedDataProtector();

    private sealed record Token(string Sha256, string FileName);
}
