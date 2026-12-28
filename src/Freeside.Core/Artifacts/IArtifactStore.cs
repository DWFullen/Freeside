namespace Freeside.Core.Artifacts;

/// <summary>A published build artifact: content-addressed by its SHA-256, which is also its storage key (ADR 0004).</summary>
public sealed record ArtifactRef
{
    public ArtifactRef(string sha256, string fileName)
    {
        if (sha256 is not { Length: 64 } || !sha256.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
        {
            throw new ArgumentException("An artifact is addressed by its SHA-256, in lowercase hex.", nameof(sha256));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        Sha256 = sha256;
        FileName = fileName;
    }

    public string Sha256 { get; }

    /// <summary>The name the buyer's browser saves it as.</summary>
    public string FileName { get; }

    /// <summary>The object key: <c>sha256/{hex}</c>. Immutable, never overwritten (AGENTS.md §5.2).</summary>
    public string Key => KeyFor(Sha256);

    public static string KeyFor(string sha256) => $"sha256/{sha256}";
}

/// <summary>
/// Where build artifacts live and how buyers fetch them (#101; AGENTS.md §5.2). Only ever hands
/// out a short-lived, read-only URL for one object, minted after the entitlement check; never a
/// bucket URL or a credential. The URL serves HTTP Range requests, so downloads can resume.
/// </summary>
public interface IArtifactStore
{
    Task<Uri> GetDownloadUrlAsync(ArtifactRef artifact, TimeSpan lifetime, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a published object on the server, for title media (#205), which this site serves from
    /// its own origin. Null if nothing is at <paramref name="sha256"/>'s address.
    /// </summary>
    Task<Stream?> OpenReadAsync(string sha256, CancellationToken cancellationToken = default);
}
