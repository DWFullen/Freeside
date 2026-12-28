using Freeside.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Catalog;

/// <summary>How a feed is ordered.</summary>
public enum FeedOrder
{
    /// <summary>Newest first listing first.</summary>
    NewReleases = 1,

    /// <summary>Newest build first, for titles that got a build after they were first listed.</summary>
    Updated = 2,
}

/// <summary>One title in a feed, with what the card needs.</summary>
/// <param name="Cover">The cover's thumbnail (#205), if the title has one.</param>
public sealed record FeedItem(string DeveloperSlug, string DeveloperName, string Slug, string Name, string? Summary, ContentClassification Classification, IReadOnlyList<string> Tags, DateTimeOffset At, Media.MediaImage? Cover = null);

/// <summary>One page of a feed.</summary>
public sealed record FeedPage(IReadOnlyList<FeedItem> Items, int Page, bool HasNext);

/// <summary>
/// The main page's feeds across all developers (#71; project.md §3.2): new releases, updated titles
/// and browsing by tag. Everything goes through <see cref="CatalogVisibility"/>, so delisted, held
/// and adult titles never appear and mature ones only after the age gate. Ordering columns are
/// indexed for listed titles (<c>ix_titles_listed_first_listed_at</c>, <c>ix_titles_listed_latest_build_at</c>)
/// and tags have a GIN index.
/// </summary>
public sealed class CatalogFeed(FreesideDbContext db)
{
    public const int PageSize = 24;

    /// <summary>Deep pages cost an offset scan and nobody reads them; search covers the rest.</summary>
    public const int MaxPage = 50;

    public async Task<FeedPage> GetAsync(FeedOrder order, bool ageAttested, string? tag = null, int page = 1, int pageSize = PageSize, CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, MaxPage);
        pageSize = Math.Clamp(pageSize, 1, PageSize);
        var titles = CatalogVisibility.Visible(db, ageAttested);
        if (tag is not null)
        {
            if (Title.NormalizeTag(tag) is not { } normalized)
            {
                return new FeedPage([], page, false);
            }

            titles = titles.Where(t => EF.Property<string[]>(t, "_tags").Contains(normalized));
        }

        var joined =
            from title in titles
            join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
            select new { title, developer.Slug, developer.DisplayName };
        var ordered = order == FeedOrder.Updated
            ? joined.Where(r => r.title.LatestBuildAt > r.title.FirstListedAt).OrderByDescending(r => r.title.LatestBuildAt).ThenBy(r => r.title.Id)
            : joined.OrderByDescending(r => r.title.FirstListedAt).ThenBy(r => r.title.Id);
        var rows = await ordered.Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        var covers = await Media.TitleMediaQueries.CoverThumbsAsync(db, [.. rows.Select(r => r.title.Id)], cancellationToken).ConfigureAwait(false);

        var items = rows.Take(pageSize).Select(r => new FeedItem(
            r.Slug, r.DisplayName, r.title.Slug, r.title.Name, r.title.Summary, r.title.Classification, r.title.Tags,
            (order == FeedOrder.Updated ? r.title.LatestBuildAt : r.title.FirstListedAt) ?? r.title.CreatedAt,
            covers.GetValueOrDefault(r.title.Id))).ToList();
        return new FeedPage(items, page, rows.Count > pageSize && page < MaxPage);
    }
}
