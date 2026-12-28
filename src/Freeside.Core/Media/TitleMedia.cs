using Freeside.Core.Catalog;

namespace Freeside.Core.Media;

public enum MediaKind
{
    /// <summary>The title's one cover image: feed cards, storefronts and the top of the product page.</summary>
    Cover = 1,

    /// <summary>One of up to <see cref="TitleMedia.MaxScreenshots"/> screenshots on the product page.</summary>
    Screenshot = 2,
}

public enum MediaState
{
    /// <summary>The original is in quarantine, waiting for the malware scan and re-encoding.</summary>
    Scanning = 1,

    /// <summary>Re-encoded and published at its content addresses; shown wherever the title is.</summary>
    Published = 2,

    /// <summary>Refused; <see cref="TitleMedia.RejectReason"/> says why. Final.</summary>
    Rejected = 3,

    /// <summary>Taken down by the developer, or replaced by a newer cover. Final.</summary>
    Removed = 4,
}

/// <summary>
/// A title's cover image or one screenshot (#205; project.md §3.1). The developer's original goes
/// to quarantine; once the malware scan is clean the worker decodes it, re-encodes it as WebP
/// (which drops every metadata block, EXIF GPS included) in a full size and a thumbnail, and
/// publishes both at their content addresses. Only the re-encoded bytes are ever served.
/// </summary>
public sealed class TitleMedia
{
    /// <summary>The largest original accepted.</summary>
    public const long MaxSourceBytes = 10 * 1024 * 1024;

    public const int MaxScreenshots = 10;

    public const int MaxAltTextLength = 250;

    public const int MinWidth = 320;

    public const int MinHeight = 180;

    /// <summary>The longest side an original may have, so a header can't ask for a huge canvas.</summary>
    public const int MaxSide = 8192;

    /// <summary>The most pixels an original may have: decoding one costs 4 bytes a pixel, 160 MB at this limit.</summary>
    public const long MaxPixels = 40_000_000;

    /// <summary>The published full size fits in this square.</summary>
    public const int FullMaxSide = 1920;

    /// <summary>The thumbnail fits in this square.</summary>
    public const int ThumbMaxSide = 640;

    public const int MaxReasonLength = 500;

    /// <summary>What every published image is.</summary>
    public const string ContentType = "image/webp";

    private TitleMedia()
    {
        AltText = "";
        BlobName = "";
        SourceKind = "";
        SourceSha256 = "";
    }

    public TitleMedia(Guid id, Guid developerId, Guid titleId, MediaKind kind, string altText, int position, ImageHeader source, string sourceSha256, long sourceBytes, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (id == Guid.Empty || developerId == Guid.Empty || titleId == Guid.Empty)
        {
            throw new ArgumentException("Media needs an ID, a developer and a title.");
        }

        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown media kind.");
        }

        if (!Build.IsSha256(sourceSha256))
        {
            throw new ArgumentException("Lowercase hex SHA-256 expected.", nameof(sourceSha256));
        }

        if (sourceBytes is <= 0 or > MaxSourceBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceBytes), sourceBytes, $"An image can be at most {MaxSourceBytes / (1024 * 1024)} MB.");
        }

        if (CheckSize(source) is { } problem)
        {
            throw new ArgumentException(problem, nameof(source));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(position);
        Id = id;
        DeveloperId = developerId;
        TitleId = titleId;
        Kind = kind;
        AltText = Alt(altText);
        Position = position;
        SourceKind = source.Kind;
        SourceWidth = source.Width;
        SourceHeight = source.Height;
        SourceSha256 = sourceSha256;
        SourceBytes = sourceBytes;
        BlobName = BlobNameFor(id);
        State = MediaState.Scanning;
        CreatedAt = UpdatedAt = Utc(now);
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    public Guid TitleId { get; private set; }

    public MediaKind Kind { get; private set; }

    /// <summary>The developer's description of the image, for screen readers and when it doesn't load.</summary>
    public string AltText { get; private set; }

    /// <summary>Screenshot order, lowest first. Always 0 for a cover.</summary>
    public int Position { get; private set; }

    public MediaState State { get; private set; }

    /// <summary>The quarantine blob: <c>media/{id}</c>. Never served.</summary>
    public string BlobName { get; private set; }

    /// <summary>The original's format, by content (<see cref="ImageTypes"/>).</summary>
    public string SourceKind { get; private set; }

    public int SourceWidth { get; private set; }

    public int SourceHeight { get; private set; }

    /// <summary>The SHA-256 of the original, as uploaded. Only for the ledger and malware blocks; never served.</summary>
    public string SourceSha256 { get; private set; }

    public long SourceBytes { get; private set; }

    /// <summary>The published full-size WebP's SHA-256, its content address. Null until published.</summary>
    public string? Sha256 { get; private set; }

    public int? Width { get; private set; }

    public int? Height { get; private set; }

    /// <summary>The published thumbnail's SHA-256.</summary>
    public string? ThumbSha256 { get; private set; }

    public int? ThumbWidth { get; private set; }

    public int? ThumbHeight { get; private set; }

    public string? RejectReason { get; private set; }

    /// <summary>The rejection broke the upload rules (bytes that aren't the image they claim, malware), so it counts towards review.</summary>
    public bool Violation { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static string BlobNameFor(Guid id) => $"media/{id:N}";

    /// <summary>Why an image of this size can't be used, or null if it can.</summary>
    public static string? CheckSize(ImageHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.Width < MinWidth || header.Height < MinHeight)
        {
            return $"The image is {header.Width} × {header.Height} pixels; it needs to be at least {MinWidth} × {MinHeight}.";
        }

        if (header.Width > MaxSide || header.Height > MaxSide || header.Pixels > MaxPixels)
        {
            return $"The image is {header.Width} × {header.Height} pixels; it can be at most {MaxSide} pixels on a side and {MaxPixels / 1_000_000} megapixels.";
        }

        return null;
    }

    /// <summary>Alt text: required, one line, at most <see cref="MaxAltTextLength"/> characters.</summary>
    public static string Alt(string? text)
    {
        var alt = Text.Required(text, MaxAltTextLength, "Alt text");
        return alt.AsSpan().IndexOfAny('\n', '\r', '\t') < 0 ? alt : throw new ArgumentException("Alt text must be one line.", nameof(text));
    }

    /// <summary>The size an image of <paramref name="width"/> × <paramref name="height"/> scales down to so it fits a <paramref name="side"/> square. Never scales up.</summary>
    public static (int Width, int Height) FitWithin(int width, int height, int side)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(side);
        var longest = Math.Max(width, height);
        if (longest <= side)
        {
            return (width, height);
        }

        // Integer arithmetic, rounded to nearest, at least 1 pixel.
        return (Math.Max(1, (int)(((long)width * side + (longest / 2)) / longest)), Math.Max(1, (int)(((long)height * side + (longest / 2)) / longest)));
    }

    public void SetAltText(string text, DateTimeOffset now)
    {
        RequireLive();
        AltText = Alt(text);
        UpdatedAt = Utc(now);
    }

    public void MarkPublished(string sha256, int width, int height, string thumbSha256, int thumbWidth, int thumbHeight, DateTimeOffset now)
    {
        if (State != MediaState.Scanning)
        {
            throw new InvalidOperationException($"Media {Id} is {State}, not {MediaState.Scanning}.");
        }

        if (!Build.IsSha256(sha256) || !Build.IsSha256(thumbSha256))
        {
            throw new ArgumentException("Lowercase hex SHA-256 expected.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thumbWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thumbHeight);
        State = MediaState.Published;
        Sha256 = sha256;
        Width = width;
        Height = height;
        ThumbSha256 = thumbSha256;
        ThumbWidth = thumbWidth;
        ThumbHeight = thumbHeight;
        UpdatedAt = Utc(now);
    }

    /// <summary>Rejects media still being scanned.</summary>
    /// <param name="violation">The upload broke the rules, as opposed to failing for our own reasons.</param>
    public void Reject(string reason, DateTimeOffset now, bool violation = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (State != MediaState.Scanning)
        {
            throw new InvalidOperationException($"Media {Id} is already {State}.");
        }

        State = MediaState.Rejected;
        Violation = violation;
        RejectReason = reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
        UpdatedAt = Utc(now);
    }

    /// <summary>Stops showing published media. The published bytes stay at their addresses, which are never overwritten.</summary>
    public void Remove(DateTimeOffset now)
    {
        if (State != MediaState.Published)
        {
            throw new InvalidOperationException($"Media {Id} is {State}; only published media can be removed.");
        }

        State = MediaState.Removed;
        UpdatedAt = Utc(now);
    }

    /// <summary>Moves a screenshot to <paramref name="position"/>.</summary>
    public void MoveTo(int position, DateTimeOffset now)
    {
        RequireLive();
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        Position = position;
        UpdatedAt = Utc(now);
    }

    private void RequireLive()
    {
        if (State is not (MediaState.Scanning or MediaState.Published))
        {
            throw new InvalidOperationException($"Media {Id} is {State}.");
        }
    }

    private static DateTimeOffset Utc(DateTimeOffset value) =>
        value.Offset == TimeSpan.Zero ? value : throw new ArgumentException("Times must be UTC.", nameof(value));
}
