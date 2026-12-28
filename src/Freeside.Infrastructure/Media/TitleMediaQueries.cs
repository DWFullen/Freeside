using Freeside.Core.Media;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Media;

/// <summary>One published image as a page shows it: served from this site at <see cref="Url"/>, with the developer's alt text.</summary>
public sealed record MediaImage(string Sha256, int Width, int Height, string AltText)
{
    public string Url => MediaPaths.For(Sha256);
}

/// <summary>A screenshot's thumbnail, linking to its full size.</summary>
public sealed record Screenshot(MediaImage Full, MediaImage Thumb);

/// <summary>A title's published media for its product page.</summary>
public sealed record TitleGallery(MediaImage? Cover, IReadOnlyList<Screenshot> Screenshots)
{
    public static TitleGallery Empty { get; } = new(null, []);
}

/// <summary>Where published media are served: <c>/media/{sha256}.webp</c> on this site (AGENTS.md §4.10).</summary>
public static class MediaPaths
{
    public const string Prefix = "/media/";
    public const string Extension = ".webp";

    public static string For(string sha256) => $"{Prefix}{sha256}{Extension}";
}

/// <summary>Reads published media for the catalog's pages (#205).</summary>
public static class TitleMediaQueries
{
    /// <summary>Each title's cover thumbnail, for feed cards and storefronts. Titles without one are left out.</summary>
    public static async Task<IReadOnlyDictionary<Guid, MediaImage>> CoverThumbsAsync(FreesideDbContext db, IReadOnlyCollection<Guid> titleIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(titleIds);
        if (titleIds.Count == 0)
        {
            return new Dictionary<Guid, MediaImage>();
        }

        var rows = await db.TitleMedia.AsNoTracking()
            .Where(m => titleIds.Contains(m.TitleId) && m.Kind == MediaKind.Cover && m.State == MediaState.Published)
            .Select(m => new { m.TitleId, m.ThumbSha256, m.ThumbWidth, m.ThumbHeight, m.AltText })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.ToDictionary(r => r.TitleId, r => new MediaImage(r.ThumbSha256!, r.ThumbWidth!.Value, r.ThumbHeight!.Value, r.AltText));
    }

    public static async Task<TitleGallery> GalleryAsync(FreesideDbContext db, Guid titleId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rows = await db.TitleMedia.AsNoTracking()
            .Where(m => m.TitleId == titleId && m.State == MediaState.Published)
            .OrderBy(m => m.Position).ThenBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var cover = rows.FirstOrDefault(m => m.Kind == MediaKind.Cover);
        return new TitleGallery(
            cover is null ? null : Full(cover),
            [.. rows.Where(m => m.Kind == MediaKind.Screenshot).Select(m => new Screenshot(Full(m), Thumb(m)))]);
    }

    private static MediaImage Full(TitleMedia m) => new(m.Sha256!, m.Width!.Value, m.Height!.Value, m.AltText);

    private static MediaImage Thumb(TitleMedia m) => new(m.ThumbSha256!, m.ThumbWidth!.Value, m.ThumbHeight!.Value, m.AltText);
}
