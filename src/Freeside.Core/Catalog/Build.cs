namespace Freeside.Core.Catalog;

public enum BuildOs
{
    Windows = 1,
    MacOS = 2,
    Linux = 3,
}

/// <summary>
/// One installer of a title for one OS and version (project.md §3.1). Immutable once created: a
/// published artifact is never overwritten (AGENTS.md §5.2), and builds are never deleted, so
/// owners can always download what they bought (P3, project.md §7). The artifact is addressed by
/// its SHA-256, which is also its R2 path (ADR 0004).
/// </summary>
public sealed class Build
{
    public const int MaxVersionLength = 64;
    public const int MaxFileNameLength = 255;

    private Build()
    {
        Version = "";
        ArtifactSha256 = "";
        FileName = "";
    }

    public Build(Guid id, Guid titleId, BuildOs os, string version, string artifactSha256, long sizeBytes, string fileName, DateTimeOffset now, string? manifestJson = null)
    {
        if (id == Guid.Empty || titleId == Guid.Empty)
        {
            throw new ArgumentException("A build needs an ID and a title.");
        }

        if (!Enum.IsDefined(os))
        {
            throw new ArgumentOutOfRangeException(nameof(os), os, "Unknown OS.");
        }

        if (sizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), sizeBytes, "A build can't be empty.");
        }

        Id = id;
        TitleId = titleId;
        Os = os;
        Version = Printable(version, MaxVersionLength, nameof(version));
        ArtifactSha256 = IsSha256(artifactSha256)
            ? artifactSha256
            : throw new ArgumentException("The artifact hash must be 64 lowercase hex characters.", nameof(artifactSha256));
        SizeBytes = sizeBytes;
        FileName = FileNameOf(fileName);
        CreatedAt = Text.Utc(now, nameof(now));
        ManifestJson = manifestJson is null || !string.IsNullOrWhiteSpace(manifestJson)
            ? manifestJson
            : throw new ArgumentException("A manifest can't be blank.", nameof(manifestJson));
    }

    public Guid Id { get; }

    public Guid TitleId { get; }

    public BuildOs Os { get; }

    /// <summary>The developer's version label, unique per title and OS.</summary>
    public string Version { get; }

    /// <summary>The artifact's SHA-256, lowercase hex: its immutable, content-addressed reference.</summary>
    public string ArtifactSha256 { get; }

    public long SizeBytes { get; }

    /// <summary>The name the buyer's download is saved as.</summary>
    public string FileName { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// The developer's signed manifest (#107, ADR 0014), published next to the build so buyers can
    /// check the download offline. Every promoted build has one; builds from before #107 don't.
    /// </summary>
    public string? ManifestJson { get; }

    /// <summary>The <c>sha256sum</c> line for this build, in binary mode.</summary>
    public string Sums => $"{ArtifactSha256} *{FileName}\n";

    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.AsSpan().IndexOfAnyExcept(CharSets.LowerHex) < 0;

    private static string Printable(string? value, int maxLength, string name)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength || value.Trim().Length != value.Length)
        {
            throw new ArgumentException($"{name} must be 1 to {maxLength} characters with no leading or trailing space.", name);
        }

        foreach (var c in value)
        {
            if (c is < ' ' or > '~')
            {
                throw new ArgumentException($"{name} must be printable ASCII.", name);
            }
        }

        return value;
    }

    // A plain file name: it goes into Content-Disposition, so no paths, quotes or separators.
    private static string FileNameOf(string? value)
    {
        var name = Printable(value, MaxFileNameLength, "fileName");
        return name.AsSpan().IndexOfAny(CharSets.FileNameReserved) < 0 && name is not ("." or "..") && name[0] != '.'
            ? name
            : throw new ArgumentException("The file name can't contain a path, quotes or reserved characters, or start with a dot.", nameof(value));
    }
}
