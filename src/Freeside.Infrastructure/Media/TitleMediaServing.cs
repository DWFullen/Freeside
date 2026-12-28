using Freeside.Core.Media;
using Freeside.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Media;

/// <summary>Who may fetch a published image, which decides how it may be cached.</summary>
public enum MediaAccess
{
    /// <summary>It belongs to a General title anyone can browse: cacheable by anyone, forever.</summary>
    Public = 1,

    /// <summary>It belongs only to Mature titles: shown after the age gate (D15), cached privately.</summary>
    AgeGated = 2,

    /// <summary>Not in the catalog (a draft, held or delisted title): only its developer sees it, as a preview.</summary>
    OwnerOnly = 3,
}

/// <summary>
/// Decides whether <c>/media/{sha256}.webp</c> may be served (#205). An image follows its title's
/// visibility (<see cref="CatalogVisibility"/>): held, adult and delisted titles' images aren't
/// served to buyers even though their addresses are unguessable, and removed images aren't served
/// at all.
/// </summary>
public sealed class TitleMediaServing(FreesideDbContext db)
{
    public async Task<MediaAccess?> AccessAsync(string sha256, Guid? accountId, CancellationToken cancellationToken = default)
    {
        if (!Core.Catalog.Build.IsSha256(sha256))
        {
            return null;
        }

        var owners = await db.TitleMedia.AsNoTracking()
            .Where(m => m.State == MediaState.Published && (m.Sha256 == sha256 || m.ThumbSha256 == sha256))
            .Select(m => new { m.TitleId, m.DeveloperId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (owners.Count == 0)
        {
            return null;
        }

        var titles = owners.Select(o => o.TitleId).Distinct().ToList();
        if (await CatalogVisibility.Visible(db, ageAttested: false).AnyAsync(t => titles.Contains(t.Id), cancellationToken).ConfigureAwait(false))
        {
            return MediaAccess.Public;
        }

        if (await CatalogVisibility.Visible(db, ageAttested: true).AnyAsync(t => titles.Contains(t.Id), cancellationToken).ConfigureAwait(false))
        {
            return MediaAccess.AgeGated;
        }

        return accountId is { } account && await IsOwnerAsync(sha256, account, cancellationToken).ConfigureAwait(false)
            ? MediaAccess.OwnerOnly
            : null;
    }

    /// <summary>Whether <paramref name="accountId"/> is the developer of a title the image is published on.</summary>
    public async Task<bool> IsOwnerAsync(string sha256, Guid accountId, CancellationToken cancellationToken = default) =>
        await (
                from m in db.TitleMedia.AsNoTracking()
                join developer in db.Developers.AsNoTracking() on m.DeveloperId equals developer.Id
                where m.State == MediaState.Published && (m.Sha256 == sha256 || m.ThumbSha256 == sha256) && developer.AccountId == accountId
                select m.Id)
            .AnyAsync(cancellationToken).ConfigureAwait(false);
}
