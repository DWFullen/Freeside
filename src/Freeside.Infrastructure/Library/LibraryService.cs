using Freeside.Core.Catalog;
using Freeside.Core.Orders;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Library;

public sealed record LibraryBuild(Guid Id, BuildOs Os, string Version, string FileName, long SizeBytes, string Sha256, DateTimeOffset CreatedAt, bool HasManifest = false);

/// <summary>An owned title. <see cref="Frozen"/>: owned, but downloads wait for a review or refund to finish.</summary>
public sealed record LibraryTitle(Guid TitleId, string Name, string DeveloperName, bool Frozen, IReadOnlyList<LibraryBuild> Builds, Guid? PurchaseId = null);

/// <summary>
/// The buyer's library (#100; project.md §3.2, §7): every title they hold an entitlement to, with
/// its installers per OS and version and their SHA-256. What a title or developer is doing now
/// (delisted, paused, closed, behind on fees) never matters here, only the entitlement (P3).
/// Revoked entitlements are left out; frozen ones are shown as frozen.
/// </summary>
public sealed class LibraryService(FreesideDbContext db)
{
    /// <summary>The most claim codes one browser keeps for a guest library.</summary>
    public const int MaxHolders = 20;

    public async Task<IReadOnlyList<LibraryTitle>> ForAsync(IReadOnlyCollection<EntitlementHolder> holders, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(holders);
        if (holders.Count == 0)
        {
            return [];
        }

        if (holders.Count > MaxHolders + 1)
        {
            throw new ArgumentException($"At most {MaxHolders + 1} holders.", nameof(holders));
        }

        var accounts = holders.Where(h => h.Kind == HolderKind.Account).Select(h => h.Id).ToList();
        var tokens = holders.Where(h => h.Kind == HolderKind.ClaimToken).Select(h => h.Id).ToList();
        var owned = await (
                from entitlement in db.Entitlements.AsNoTracking()
                where entitlement.Status != EntitlementStatus.Revoked
                    && ((entitlement.HolderKind == HolderKind.Account && accounts.Contains(entitlement.HolderId))
                        || (entitlement.HolderKind == HolderKind.ClaimToken && tokens.Contains(entitlement.HolderId)))
                join title in db.Titles.AsNoTracking() on entitlement.TitleId equals title.Id
                join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                select new { entitlement.Id, entitlement.TitleId, entitlement.Status, entitlement.OrderId, Title = title.Name, Developer = developer.DisplayName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (owned.Count == 0)
        {
            return [];
        }

        var titleIds = owned.Select(o => o.TitleId).Distinct().ToList();
        var builds = await db.Builds.AsNoTracking()
            .Where(b => titleIds.Contains(b.TitleId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return [.. owned
            .GroupBy(o => o.TitleId)
            .Select(g => new LibraryTitle(
                g.Key,
                g.First().Title,
                g.First().Developer,

                // Bought twice and one copy frozen: the other copy still downloads.
                g.All(o => o.Status == EntitlementStatus.Frozen),
                [.. builds.Where(b => b.TitleId == g.Key)
                    .OrderBy(b => b.Os).ThenByDescending(b => b.CreatedAt)
                    .Select(b => new LibraryBuild(b.Id, b.Os, b.Version, b.FileName, b.SizeBytes, b.ArtifactSha256, b.CreatedAt, b.ManifestJson != null))],

                // A bought copy, for the refund link (#117). Free claims have nothing to refund.
                g.Where(o => o.OrderId != null && o.Status == EntitlementStatus.Active).Select(o => (Guid?)o.Id).FirstOrDefault()))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Whether a claim code belongs to any order, so a guest can open its library.</summary>
    public Task<bool> IsKnownClaimAsync(EntitlementHolder holder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(holder);
        return db.Orders.AsNoTracking().AnyAsync(o => o.HolderKind == holder.Kind && o.HolderId == holder.Id, cancellationToken);
    }
}
