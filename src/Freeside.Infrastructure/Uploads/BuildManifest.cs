using System.Globalization;
using Freeside.Core.Uploads;
using Freeside.Infrastructure.Payouts.Signed;

namespace Freeside.Infrastructure.Uploads;

/// <summary>
/// The signed build manifest (#107, ADR 0014): a regular Nostr event of kind <see cref="Kind"/>,
/// signed by the developer's NIP-05-pinned key (the same key as their payout configs, ADR 0010).
/// Its content is a <c>sha256sum</c> file, so a buyer can save it next to the download and run
/// <c>sha256sum -c</c>; its tags repeat the file's hash, size and name, and the title, OS, version
/// and host it's for, so a manifest can't be replayed onto another build or environment.
/// </summary>
public static class BuildManifest
{
    /// <summary>A regular kind next to the payout commitment's 8811; not in the Nostr registry of kinds, checked 2026-12-22.</summary>
    public const int Kind = 8812;

    public const string Alt = "Freeside build manifest";

    /// <summary>What the developer's signer is asked to sign for <paramref name="upload"/>.</summary>
    public static (IReadOnlyList<IReadOnlyList<string>> Tags, string Content) Template(string host, BuildUpload upload)
    {
        ArgumentNullException.ThrowIfNull(upload);
        var sha = upload.Sha256 ?? throw new InvalidOperationException("The upload hasn't been hashed yet.");
        IReadOnlyList<IReadOnlyList<string>> tags =
        [
            ["alt", Alt],
            ["host", host],
            ["title", upload.TitleId.ToString("D")],
            ["os", upload.Os.ToString()],
            ["version", upload.Version],
            ["file", sha, upload.DeclaredSize.ToString(CultureInfo.InvariantCulture), upload.FileName],
        ];
        return (tags, Sums(sha, upload.FileName));
    }

    /// <summary>A <c>sha256sum</c> line, in binary mode.</summary>
    public static string Sums(string sha256, string fileName) => $"{sha256} *{fileName}\n";

    /// <summary>
    /// Checks <paramref name="manifest"/> for <paramref name="upload"/>. <see cref="ManifestCheck.Refused"/>
    /// means the event isn't a valid manifest for this build from this developer (nothing changes);
    /// <see cref="ManifestCheck.BytesDiffer"/> means it is, but the uploaded bytes aren't what it names.
    /// </summary>
    public static (ManifestCheck Result, string Reason) Check(NostrEvent manifest, string host, string pubKey, BuildUpload upload)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(upload);
        if (manifest.Kind != Kind)
        {
            return (ManifestCheck.Refused, "That isn't a build manifest event.");
        }

        if (!manifest.Verify())
        {
            return (ManifestCheck.Refused, "The manifest's signature doesn't verify.");
        }

        if (!string.Equals(manifest.PubKey, pubKey, StringComparison.Ordinal))
        {
            return (ManifestCheck.Refused, "The manifest isn't signed by your registered Nostr key.");
        }

        foreach (var (name, value) in new[] { ("host", host), ("title", upload.TitleId.ToString("D")), ("os", upload.Os.ToString()), ("version", upload.Version) })
        {
            if (manifest.Tags.Count(t => t.Count >= 1 && t[0] == name) != 1 || !string.Equals(manifest.Tag(name), value, StringComparison.Ordinal))
            {
                return (ManifestCheck.Refused, $"The manifest is for a different {name}.");
            }
        }

        var files = manifest.Tags.Where(t => t.Count >= 1 && t[0] == "file").ToList();
        if (files.Count != 1 || files[0].Count != 4)
        {
            return (ManifestCheck.Refused, "The manifest must name exactly one file.");
        }

        var file = files[0];
        if (!string.Equals(manifest.Content, Sums(file[1], file[3]), StringComparison.Ordinal))
        {
            return (ManifestCheck.Refused, "The manifest's checksum line doesn't match its file tag.");
        }

        if (!string.Equals(file[3], upload.FileName, StringComparison.Ordinal)
            || !string.Equals(file[2], upload.DeclaredSize.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            || !string.Equals(file[1], upload.Sha256, StringComparison.Ordinal))
        {
            return (ManifestCheck.BytesDiffer, "The uploaded file doesn't match the signed manifest (name, size or SHA-256).");
        }

        return (ManifestCheck.Valid, "");
    }
}

public enum ManifestCheck
{
    Valid = 1,
    Refused = 2,
    BytesDiffer = 3,
}
