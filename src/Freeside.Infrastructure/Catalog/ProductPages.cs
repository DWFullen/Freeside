using Freeside.Core.Catalog;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Catalog;

/// <summary>One version on a product page: its builds by OS and the developer's changelog.</summary>
public sealed record ProductVersion(string Version, IReadOnlyList<BuildOs> Platforms, string? Changelog, DateTimeOffset ReleasedAt);

/// <summary>A title's product page as buyers see it (#70).</summary>
/// <param name="Gallery">The cover and screenshots (#205).</param>
public sealed record ProductView(Developer Developer, Title Title, IReadOnlyList<ProductVersion> Versions, ExchangeRate? Rate, int RefundDays, Media.TitleGallery Gallery)
{
    /// <summary>Mature titles need the age gate first (D15). Adult and held titles never reach here.</summary>
    public bool NeedsAgeGate => CatalogVisibility.NeedsAgeGate(Title);

    /// <summary>A paused developer's titles can be seen but not bought (P7).</summary>
    public bool CanBuy => Developer.CanSell && Title.IsOnSale && Title.Price is not null;
}

/// <summary>
/// Reads product pages at <c>/{dev-slug}/{title-slug}</c> (#70; project.md §3.2). Only titles that
/// browse would show are found; delisted ones are found by their owners in the library (P3). The
/// price is converted at the current checkout rate for display only; when no rate is available the
/// page shows the developer's unit alone and checkout locks the real rate.
/// </summary>
public sealed partial class ProductPages(FreesideDbContext db, IServiceProvider services, ILogger<ProductPages> logger)
{
    public async Task<ProductView?> GetAsync(string developerSlug, string titleSlug, CancellationToken cancellationToken = default)
    {
        if (!Slugs.IsValidDeveloperSlug(developerSlug) || !Slugs.IsValid(titleSlug))
        {
            return null;
        }

        var found = await (
                from title in CatalogVisibility.Visible(db, ageAttested: true)
                join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                where developer.Slug == developerSlug && title.Slug == titleSlug
                select new { title, developer })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return null;
        }

        var builds = await db.Builds.AsNoTracking().Where(b => b.TitleId == found.title.Id)
            .Select(b => new { b.Version, b.Os, b.CreatedAt }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var changelogs = await db.TitleVersions.AsNoTracking().Where(v => v.TitleId == found.title.Id)
            .ToDictionaryAsync(v => v.Version, v => v.Changelog, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var versions = builds.GroupBy(b => b.Version, StringComparer.Ordinal)
            .Select(g => new ProductVersion(g.Key, [.. g.Select(b => b.Os).Distinct().Order()], changelogs.GetValueOrDefault(g.Key), g.Min(b => b.CreatedAt)))
            .OrderByDescending(v => v.ReleasedAt)
            .ToList();

        var rate = found.title.Price is { Kind: not PriceKind.Free } ? await RateAsync(cancellationToken).ConfigureAwait(false) : null;
        var gallery = await Media.TitleMediaQueries.GalleryAsync(db, found.title.Id, cancellationToken).ConfigureAwait(false);
        return new ProductView(found.developer, found.title, versions, rate, Math.Max(RefundPolicy.FloorDays, found.developer.RefundWindowDays), gallery);
    }

    private async Task<ExchangeRate?> RateAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<IRateSource>() is not { } source)
        {
            return null;
        }

        try
        {
            return await source.GetUsdRateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RateUnavailableException ex)
        {
            LogNoRate(ex.Message);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Product page shown without a converted price: {Reason}")]
    private partial void LogNoRate(string reason);
}
