using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace Freeside.Infrastructure.Catalog;

/// <summary>
/// Catalog search on Postgres full text (#72; AGENTS.md §1: no separate search engine). Titles and
/// developers each carry a stored, generated <c>search_vector</c> with a GIN index. The buyer's text
/// goes to <c>websearch_to_tsquery</c> as a parameter, so quotes, <c>-</c> and <c>or</c> work and
/// nothing they type can break or change the query. Results follow <see cref="CatalogVisibility"/>.
/// </summary>
public sealed class CatalogSearch(FreesideDbContext db)
{
    public const string VectorProperty = "SearchVector";
    public const int MaxQueryLength = 100;
    public const int PageSize = 24;
    public const int MaxPage = 20;

    /// <summary>Trims, collapses whitespace, drops control characters and cuts to <see cref="MaxQueryLength"/>; null when nothing's left.</summary>
    public static string? Normalize(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var parts = query.Where(c => !char.IsControl(c)).ToArray();
        var text = string.Join(' ', new string(parts).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > MaxQueryLength)
        {
            text = text[..MaxQueryLength].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }

    public async Task<FeedPage> SearchAsync(string? query, bool ageAttested, int page = 1, CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, MaxPage);
        if (Normalize(query) is not { } text)
        {
            return new FeedPage([], page, false);
        }

        var rows = await (
                from title in CatalogVisibility.Visible(db, ageAttested)
                join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                let q = EF.Functions.WebSearchToTsQuery("english", text)
                let titleVector = EF.Property<NpgsqlTsVector>(title, VectorProperty)
                let developerVector = EF.Property<NpgsqlTsVector>(developer, VectorProperty)
                where titleVector.Matches(q) || developerVector.Matches(q)
                orderby titleVector.Rank(q) + developerVector.Rank(q) descending, title.FirstListedAt descending, title.Id
                select new { title, developer.Slug, developer.DisplayName })
            .Skip((page - 1) * PageSize).Take(PageSize + 1)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var covers = await Media.TitleMediaQueries.CoverThumbsAsync(db, [.. rows.Select(r => r.title.Id)], cancellationToken).ConfigureAwait(false);

        var items = rows.Take(PageSize).Select(r => new FeedItem(
            r.Slug, r.DisplayName, r.title.Slug, r.title.Name, r.title.Summary, r.title.Classification, r.title.Tags,
            r.title.FirstListedAt ?? r.title.CreatedAt, covers.GetValueOrDefault(r.title.Id))).ToList();
        return new FeedPage(items, page, rows.Count > PageSize && page < MaxPage);
    }
}
