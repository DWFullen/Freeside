using Freeside.Core.Catalog;

namespace Freeside.Core.Uploads;

/// <summary>Where a build upload is in the pipeline (#104 to #108; project.md §8).</summary>
public enum UploadState
{
    /// <summary>Created; the developer is uploading blocks to quarantine.</summary>
    Pending = 1,

    /// <summary>All blocks committed in quarantine; waiting for checks.</summary>
    Uploaded = 2,

    /// <summary>Type and size passed; waiting for the malware scan.</summary>
    Scanning = 3,

    /// <summary>Scan clean and the manifest matches; waiting for promotion.</summary>
    Verified = 4,

    /// <summary>Copied to the delivery store at its content address. Final.</summary>
    Promoted = 5,

    /// <summary>Refused; <see cref="BuildUpload.RejectReason"/> says why. Final.</summary>
    Rejected = 6,
}

/// <summary>
/// One installer file on its way from the developer to buyers (#104; project.md §8). It starts in
/// the quarantine store, which buyers can never read, and becomes a <see cref="Build"/> only once
/// promoted. States only move forward; a rejection is final.
/// </summary>
public sealed class BuildUpload
{
    public const int MaxReasonLength = 500;

    /// <summary>Added to every grant's recorded end, for the store's clock and the time the grant takes to mint.</summary>
    public static readonly TimeSpan GrantMargin = TimeSpan.FromMinutes(5);

    private BuildUpload()
    {
        Version = "";
        FileName = "";
        BlobName = "";
    }

    public BuildUpload(Guid id, Guid developerId, Guid titleId, BuildOs os, string version, string fileName, long declaredSize, DateTimeOffset now)
    {
        if (id == Guid.Empty || developerId == Guid.Empty || titleId == Guid.Empty)
        {
            throw new ArgumentException("An upload needs an ID, a developer and a title.");
        }

        if (declaredSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(declaredSize), declaredSize, "A build can't be empty.");
        }

        // The same rules as the build it becomes.
        _ = new Build(Guid.NewGuid(), titleId, os, version, new string('0', 64), declaredSize, fileName, now);
        Id = id;
        DeveloperId = developerId;
        TitleId = titleId;
        Os = os;
        Version = version;
        FileName = fileName;
        DeclaredSize = declaredSize;
        BlobName = BlobNameFor(id);
        State = UploadState.Pending;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    public Guid TitleId { get; private set; }

    public BuildOs Os { get; private set; }

    public string Version { get; private set; }

    public string FileName { get; private set; }

    /// <summary>The size the developer said, checked against the committed blob.</summary>
    public long DeclaredSize { get; private set; }

    /// <summary>The quarantine blob: <c>uploads/{id}</c>. Never a content address: nothing here is trusted yet.</summary>
    public string BlobName { get; private set; }

    public UploadState State { get; private set; }

    /// <summary>The SHA-256 of the committed bytes, computed server-side; null until then.</summary>
    public string? Sha256 { get; private set; }

    /// <summary>The detected file type (#105), null until checked.</summary>
    public string? FileKind { get; private set; }

    /// <summary>Why it was rejected, safe to show the developer.</summary>
    public string? RejectReason { get; private set; }

    /// <summary>The rejection broke the upload rules (type, size, malware, manifest), so it counts towards review (#105).</summary>
    public bool Violation { get; private set; }

    /// <summary>When the malware scan came back clean (#106), or null.</summary>
    public DateTimeOffset? ScanCleanAt { get; private set; }

    /// <summary>The developer's signed manifest for these bytes (#107), a Nostr event, once accepted.</summary>
    public string? ManifestJson { get; private set; }

    /// <summary>The build it became, once promoted.</summary>
    public Guid? BuildId { get; private set; }

    /// <summary>
    /// When the last write grant handed out expires. Until then the developer could still change the
    /// blob, so nothing is checked, scanned or promoted before it (#106).
    /// </summary>
    public DateTimeOffset WritableUntil { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsFinal => State is UploadState.Promoted or UploadState.Rejected;

    public static string BlobNameFor(Guid id) => $"uploads/{id:N}";

    /// <summary>Records a write grant that lasts until <paramref name="until"/>. Call before handing it out.</summary>
    public void Granted(DateTimeOffset until)
    {
        if (State != UploadState.Pending)
        {
            throw new InvalidOperationException($"Upload {Id} is {State}; it takes no more writes.");
        }

        if (until > WritableUntil)
        {
            WritableUntil = until;
        }
    }

    public void MarkUploaded(DateTimeOffset now) => Move(UploadState.Pending, UploadState.Uploaded, now);

    /// <summary>Type and size passed (#105); the bytes hash to <paramref name="sha256"/>.</summary>
    public void MarkChecked(string sha256, string fileKind, DateTimeOffset now)
    {
        if (!Build.IsSha256(sha256))
        {
            throw new ArgumentException("Lowercase hex SHA-256 expected.", nameof(sha256));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(fileKind);
        Move(UploadState.Uploaded, UploadState.Scanning, now);
        Sha256 = sha256;
        FileKind = fileKind;
    }

    public void MarkScanClean(DateTimeOffset now)
    {
        RequireState(UploadState.Scanning);
        ScanCleanAt ??= now;
    }

    /// <summary>Keeps the developer's signed manifest, already checked against these bytes.</summary>
    public void AttachManifest(string eventJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventJson);
        RequireState(UploadState.Scanning);
        ManifestJson = eventJson;
    }

    /// <summary>Both the scan and the manifest passed (#106, #107).</summary>
    public void MarkVerified(DateTimeOffset now)
    {
        if (ScanCleanAt is null || ManifestJson is null)
        {
            throw new InvalidOperationException($"Upload {Id} needs a clean scan and a signed manifest first.");
        }

        Move(UploadState.Scanning, UploadState.Verified, now);
    }

    private void RequireState(UploadState state)
    {
        if (State != state)
        {
            throw new InvalidOperationException($"Upload {Id} is {State}, not {state}.");
        }
    }

    public void MarkPromoted(Guid buildId, DateTimeOffset now)
    {
        Move(UploadState.Verified, UploadState.Promoted, now);
        BuildId = buildId;
    }

    /// <summary>Rejects from any state that isn't final.</summary>
    /// <param name="violation">The upload broke the rules, as opposed to being abandoned or failing for our own reasons.</param>
    public void Reject(string reason, DateTimeOffset now, bool violation = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (IsFinal)
        {
            throw new InvalidOperationException($"Upload {Id} is already {State}.");
        }

        State = UploadState.Rejected;
        Violation = violation;
        RejectReason = reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
        UpdatedAt = now;
    }

    private void Move(UploadState from, UploadState to, DateTimeOffset now)
    {
        if (State != from)
        {
            throw new InvalidOperationException($"Upload {Id} is {State}, not {from}; it can't become {to}.");
        }

        State = to;
        UpdatedAt = now;
    }
}
