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
public sealed class FakeArtifactStore(IOptions<ArtifactOptions> options, IDataProtectionProvider dataProtection) : IArtifactStore, IFakeService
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

    private ITimeLimitedDataProtector Protector() => dataProtection.CreateProtector(_purpose).ToTimeLimitedDataProtector();

    private sealed record Token(string Sha256, string FileName);
}
