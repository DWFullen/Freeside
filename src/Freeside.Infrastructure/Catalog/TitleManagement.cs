using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Fees;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Catalog;

/// <summary>A catalog change the developer can fix. The message is safe to show them.</summary>
public sealed class TitleEditRefusedException : Exception
{
    public TitleEditRefusedException()
    {
    }

    public TitleEditRefusedException(string message)
        : base(message)
    {
    }

    public TitleEditRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What the developer's title page shows: the title, its builds by version and the changelogs.</summary>
public sealed record ManagedTitle(Title Title, string DeveloperSlug, IReadOnlyList<Build> Builds, IReadOnlyList<TitleVersion> Versions);

/// <summary>
/// The developer's side of the catalog (#68; project.md §3.1): create titles, edit the store page,
/// set the price, classify, write changelogs, list and delist. Every call is checked against the
/// signed-in account: a title that isn't the developer's is treated as missing. Builds come only
/// from the upload pipeline (#108); delisting stops new sales and nothing else (P3).
/// </summary>
public sealed class TitleManagement(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, TitleListing listing, TimeProvider time)
{
    public async Task<Developer?> DeveloperAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        await db.Developers.AsNoTracking().SingleOrDefaultAsync(d => d.AccountId == accountId, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Title>> MineAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var developer = await RequireDeveloperAsync(accountId, cancellationToken).ConfigureAwait(false);
        return await db.Titles.AsNoTracking().Where(t => t.DeveloperId == developer.Id).OrderBy(t => t.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Title> CreateAsync(Guid accountId, string slug, string name, CancellationToken cancellationToken = default)
    {
        var developer = await RequireDeveloperAsync(accountId, cancellationToken).ConfigureAwait(false);
        Title title;
        try
        {
            title = new Title(Guid.NewGuid(), developer.Id, (slug ?? "").Trim().ToLowerInvariant(), name, time.GetUtcNow());
        }
        catch (ArgumentException ex)
        {
            throw new TitleEditRefusedException(ex.Message, ex);
        }

        if (await db.Titles.AnyAsync(t => t.DeveloperId == developer.Id && t.Slug == title.Slug, cancellationToken).ConfigureAwait(false))
        {
            throw new TitleEditRefusedException($"You already have a title at /{developer.Slug}/{title.Slug}.");
        }

        db.Titles.Add(title);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return title;
    }

    public async Task<ManagedTitle> GetAsync(Guid accountId, Guid titleId, CancellationToken cancellationToken = default)
    {
        var developer = await RequireDeveloperAsync(accountId, cancellationToken).ConfigureAwait(false);
        var title = await db.Titles.AsNoTracking().SingleOrDefaultAsync(t => t.Id == titleId && t.DeveloperId == developer.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new TitleNotFoundException();
        var builds = await db.Builds.AsNoTracking().Where(b => b.TitleId == titleId).OrderByDescending(b => b.CreatedAt).ThenBy(b => b.Os).ToListAsync(cancellationToken).ConfigureAwait(false);
        var versions = await db.TitleVersions.AsNoTracking().Where(v => v.TitleId == titleId).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ManagedTitle(title, developer.Slug, builds, versions);
    }

    public Task UpdateStorePageAsync(Guid accountId, Guid titleId, string name, string? summary, string? description, string? systemRequirements, string? descriptors, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, titleId, (title, now) =>
        {
            var list = (descriptors ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            title.UpdateStorePage(name, summary, description, systemRequirements, list, now);
            return null;
        }, cancellationToken);

    /// <summary>Browse tags (#71), comma-separated.</summary>
    public Task SetTagsAsync(Guid accountId, Guid titleId, string? tags, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, titleId, (title, now) =>
        {
            title.SetTags((tags ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), now);
            return null;
        }, cancellationToken);

    public Task SetPriceAsync(Guid accountId, Guid titleId, TitlePrice price, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, titleId, (title, now) =>
        {
            var before = title.Price?.ToString() ?? "none";
            title.SetPrice(price, now);
            return ("title.price", before, price.ToString());
        }, cancellationToken);

    /// <summary>A listed title classified adult before adult titles open goes to the holding queue (P10, ADR 0009).</summary>
    public Task ClassifyAsync(Guid accountId, Guid titleId, ContentClassification classification, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, titleId, (title, now) =>
        {
            var before = $"{title.Classification}/{title.Status}";
            title.Classify(classification, TitleListing.AdultTitlesOpen, now);
            return ("title.classification", before, $"{title.Classification}/{title.Status}");
        }, cancellationToken);

    /// <summary>Lists the title (after its listing fee; adult titles are held). See <see cref="TitleListing"/>.</summary>
    public async Task<TitleStatus> ListAsync(Guid accountId, Guid titleId, string correlationId, bool ownershipAttested, CancellationToken cancellationToken = default)
    {
        var developer = await RequireDeveloperAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (!await db.Titles.AnyAsync(t => t.Id == titleId && t.DeveloperId == developer.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new TitleNotFoundException();
        }

        try
        {
            return await listing.ListAsync(developer.Id, titleId, $"account:{accountId:D}", correlationId, ownershipAttested, cancellationToken).ConfigureAwait(false);
        }
        catch (ListingRefusedException ex)
        {
            throw new TitleEditRefusedException(ex.Message, ex);
        }
    }

    /// <summary>Stops new sales. Owners keep their entitlements and every build (P3).</summary>
    public Task DelistAsync(Guid accountId, Guid titleId, CancellationToken cancellationToken = default) =>
        EditAsync(accountId, titleId, (title, now) =>
        {
            var before = title.Status.ToString();
            title.Delist(now);
            return ("title.status", before, title.Status.ToString());
        }, cancellationToken);

    /// <summary>Writes or replaces the changelog for <paramref name="version"/>; a version needs at least one build.</summary>
    public async Task SetChangelogAsync(Guid accountId, Guid titleId, string version, string changelog, CancellationToken cancellationToken = default)
    {
        var managed = await GetAsync(accountId, titleId, cancellationToken).ConfigureAwait(false);
        if (!managed.Builds.Any(b => b.Version == version))
        {
            throw new TitleEditRefusedException("Upload a build of that version first.");
        }

        var now = time.GetUtcNow();
        try
        {
            var existing = await db.TitleVersions.SingleOrDefaultAsync(v => v.TitleId == titleId && v.Version == version, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                db.TitleVersions.Add(new TitleVersion(titleId, version, changelog, now));
            }
            else
            {
                existing.Edit(changelog, now);
            }
        }
        catch (ArgumentException ex)
        {
            throw new TitleEditRefusedException(ex.Message, ex);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EditAsync(Guid accountId, Guid titleId, Func<Title, DateTimeOffset, (string Type, string Before, string After)?> change, CancellationToken cancellationToken)
    {
        var developer = await RequireDeveloperAsync(accountId, cancellationToken).ConfigureAwait(false);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var title = await db.Titles.SingleOrDefaultAsync(t => t.Id == titleId && t.DeveloperId == developer.Id, ct).ConfigureAwait(false)
                    ?? throw new TitleNotFoundException();
                var now = time.GetUtcNow();
                (string Type, string Before, string After)? audit;
                try
                {
                    audit = change(title, now);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    throw new TitleEditRefusedException(ex.Message, ex);
                }

                if (audit is { } row && row.Before != row.After)
                {
                    await ledger.AppendAsync(new LedgerEntry
                    {
                        OccurredAt = now,
                        EntryType = row.Type,
                        SubjectType = "title",
                        SubjectId = title.Id.ToString("D"),
                        PreviousState = Cut(row.Before),
                        NextState = Cut(row.After),
                        Source = "developer",
                        Actor = $"account:{accountId:D}",
                        CorrelationId = title.Id.ToString("N"),
                    }, ct).ConfigureAwait(false);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Developer> RequireDeveloperAsync(Guid accountId, CancellationToken cancellationToken) =>
        await DeveloperAsync(accountId, cancellationToken).ConfigureAwait(false) ?? throw new TitleNotFoundException();

    private static string Cut(string value) => value.Length <= LedgerEntry.MaxNameLength ? value : value[..LedgerEntry.MaxNameLength];
}

/// <summary>No such title for this developer: missing and not-yours look the same on purpose.</summary>
public sealed class TitleNotFoundException : Exception
{
    public TitleNotFoundException()
        : base("No such title.")
    {
    }

    public TitleNotFoundException(string message)
        : base(message)
    {
    }

    public TitleNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
