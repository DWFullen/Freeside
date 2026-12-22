using Freeside.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Catalog;

/// <summary>A storefront as buyers see it: the developer, their branding and the titles this viewer may see.</summary>
public sealed record StorefrontView(Developer Developer, Storefront? Branding, IReadOnlyList<Title> Titles)
{
    /// <summary>Paused developers keep their page and titles, but nothing can be bought (P7).</summary>
    public bool CanSell => Developer.CanSell;
}

/// <summary>
/// Developer storefronts at <c>/{dev-slug}</c> (#69; project.md §3.1). A closed developer has no
/// storefront; a paused one still shows its titles with purchase turned off. Titles go through
/// <see cref="CatalogVisibility"/>, so delisted, held and adult titles never appear, and mature
/// ones only after the age gate. Owners reach their builds through the library either way (P3).
/// </summary>
public sealed class Storefronts(FreesideDbContext db, TimeProvider time)
{
    public async Task<StorefrontView?> GetAsync(string slug, bool ageAttested, CancellationToken cancellationToken = default)
    {
        if (!Slugs.IsValidDeveloperSlug(slug))
        {
            return null;
        }

        var developer = await db.Developers.AsNoTracking()
            .SingleOrDefaultAsync(d => d.Slug == slug && d.Status != DeveloperStatus.Closed, cancellationToken).ConfigureAwait(false);
        if (developer is null)
        {
            return null;
        }

        var branding = await db.Storefronts.AsNoTracking().SingleOrDefaultAsync(s => s.DeveloperId == developer.Id, cancellationToken).ConfigureAwait(false);
        var titles = await CatalogVisibility.Visible(db, ageAttested)
            .Where(t => t.DeveloperId == developer.Id)
            .OrderByDescending(t => t.FirstListedAt).ThenBy(t => t.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new StorefrontView(developer, branding, titles);
    }

    /// <summary>The accent colour for <c>/{dev-slug}/theme.css</c>, or null for none.</summary>
    public async Task<string?> AccentAsync(string slug, CancellationToken cancellationToken = default) =>
        !Slugs.IsValidDeveloperSlug(slug)
            ? null
            : await db.Storefronts.AsNoTracking()
                .Where(s => db.Developers.Any(d => d.Id == s.DeveloperId && d.Slug == slug && d.Status != DeveloperStatus.Closed))
                .Select(s => s.AccentColor).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<Storefront?> MineAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        await db.Storefronts.AsNoTracking()
            .Where(s => db.Developers.Any(d => d.Id == s.DeveloperId && d.AccountId == accountId))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Saves the developer's tagline, about page and accent colour. Bad values are refused with a message for them.</summary>
    public async Task UpdateAsync(Guid accountId, string? tagline, string? about, string? accentColor, CancellationToken cancellationToken = default)
    {
        var developer = await db.Developers.AsNoTracking().SingleOrDefaultAsync(d => d.AccountId == accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new TitleNotFoundException();
        var now = time.GetUtcNow();
        var storefront = await db.Storefronts.SingleOrDefaultAsync(s => s.DeveloperId == developer.Id, cancellationToken).ConfigureAwait(false);
        if (storefront is null)
        {
            storefront = new Storefront(developer.Id, now);
            db.Storefronts.Add(storefront);
        }

        try
        {
            storefront.Update(tagline, about, string.IsNullOrWhiteSpace(accentColor) ? null : accentColor.Trim().ToLowerInvariant(), now);
        }
        catch (ArgumentException ex)
        {
            throw new TitleEditRefusedException(ex.Message, ex);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
