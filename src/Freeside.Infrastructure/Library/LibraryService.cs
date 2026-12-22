using Freeside.Core.Catalog;
using Freeside.Core.Orders;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Library;

public sealed record LibraryBuild(Guid Id, BuildOs Os, string Version, string FileName, long SizeBytes, string Sha256, DateTimeOffset CreatedAt, bool HasManifest = false);

/// <summary>An owned title. <see cref="Frozen"/>: owned, but downloads wait for a review or refund to finish.</summary>
public sealed record LibraryTitle(Guid TitleId, string Name, string DeveloperName, bool Frozen, IReadOnlyList<LibraryBuild> Builds, Guid? PurchaseId = null)
{
    /// <summary>Builds blocked as malware (ADR 0016): not downloadable, listed so owners can find and delete their copy.</summary>
    public IReadOnlyList<LibraryBuild> Blocked { get; init; } = [];
}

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

        if (holders.Count > ClaimCodes.MaxHolders + 1)
        {
            throw new ArgumentException($"At most {ClaimCodes.MaxHolders + 1} holders.", nameof(holders));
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

        // Every build stays listed, older versions included, unless its developer withdrew it
        // before anyone downloaded it (#103).
        var withdrawn = await Catalog.BuildRetention.WithdrawnAsync(db, [.. builds.Select(b => b.Id)], cancellationToken).ConfigureAwait(false);
        builds.RemoveAll(b => withdrawn.Contains(b.Id));

        // The one exception to P3: bytes confirmed as malware (#249, ADR 0016).
        var blockedHashes = await Operations.Takedowns.BlockedAsync(db, [.. builds.Select(b => b.ArtifactSha256).Distinct()], cancellationToken).ConfigureAwait(false);
        var blocked = builds.Where(b => blockedHashes.Contains(b.ArtifactSha256)).ToList();
        builds.RemoveAll(b => blockedHashes.Contains(b.ArtifactSha256));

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
                g.Where(o => o.OrderId != null && o.Status == EntitlementStatus.Active).Select(o => (Guid?)o.Id).FirstOrDefault())
            {
                Blocked = [.. blocked.Where(b => b.TitleId == g.Key).OrderBy(b => b.Os).ThenByDescending(b => b.CreatedAt)
                    .Select(b => new LibraryBuild(b.Id, b.Os, b.Version, b.FileName, b.SizeBytes, b.ArtifactSha256, b.CreatedAt))],
            })
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The buyer's whole library as one JSON document (#102; project.md §7): every owned title with
    /// its builds' checksums, and the signed receipt of every purchase, plus the platform's receipt
    /// keys. Enough to prove ownership and check downloads offline, even if Freeside goes away.
    /// </summary>
    public async Task<LibraryExport> ExportAsync(IReadOnlyCollection<EntitlementHolder> holders, string host, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var titles = await ForAsync(holders, cancellationToken).ConfigureAwait(false);
        var accounts = holders.Where(h => h.Kind == HolderKind.Account).Select(h => h.Id).ToList();
        var tokens = holders.Where(h => h.Kind == HolderKind.ClaimToken).Select(h => h.Id).ToList();
        var receipts = holders.Count == 0 ? [] : await (
                from entitlement in db.Entitlements.AsNoTracking()
                where entitlement.OrderId != null && entitlement.Status != EntitlementStatus.Revoked
                    && ((entitlement.HolderKind == HolderKind.Account && accounts.Contains(entitlement.HolderId))
                        || (entitlement.HolderKind == HolderKind.ClaimToken && tokens.Contains(entitlement.HolderId)))
                join receipt in db.Receipts.AsNoTracking() on entitlement.OrderId equals receipt.OrderId
                select new { entitlement.TitleId, receipt.Id, receipt.Payload, receipt.Jws, receipt.KeyId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var keys = await db.Set<Receipts.ReceiptKeyRecord>().AsNoTracking().OrderBy(k => k.FirstUsedAt).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new LibraryExport(
            "freeside-library-export",
            1,
            host,
            now,
            [.. keys.Select(ReceiptKeys.Jwk)],
            [.. titles.Select(t => new LibraryExportTitle(
                t.TitleId,
                t.Name,
                t.DeveloperName,
                [.. t.Builds.Select(b => new LibraryExportBuild(b.Os.ToString(), b.Version, b.FileName, b.SizeBytes, b.Sha256))],
                [.. receipts.Where(r => r.TitleId == t.TitleId).DistinctBy(r => r.Id)
                    .Select(r => new LibraryExportReceipt(r.Id, System.Text.Json.JsonDocument.Parse(r.Payload).RootElement.Clone(), r.Jws, r.KeyId))]))]);
    }
}

public sealed record LibraryExport(
    string Format,
    int Version,
    string Host,
    DateTimeOffset ExportedAt,
    IReadOnlyList<ReceiptJwk> ReceiptKeys,
    IReadOnlyList<LibraryExportTitle> Titles);

public sealed record LibraryExportTitle(Guid TitleId, string Name, string Developer, IReadOnlyList<LibraryExportBuild> Builds, IReadOnlyList<LibraryExportReceipt> Receipts);

public sealed record LibraryExportBuild(string Os, string Version, string FileName, long SizeBytes, string Sha256);

/// <summary>A receipt: the payload as JSON, and the platform's JWS over it (null while signing is pending).</summary>
public sealed record LibraryExportReceipt(Guid ReceiptId, System.Text.Json.JsonElement Payload, string? Jws, string? KeyId);

/// <summary>A receipt key as a JWK (RFC 7517), for <c>/.well-known/freeside-receipt-keys.json</c> and exports.</summary>
public sealed record ReceiptJwk(
    [property: System.Text.Json.Serialization.JsonPropertyName("kty")] string Kty,
    [property: System.Text.Json.Serialization.JsonPropertyName("crv")] string Crv,
    [property: System.Text.Json.Serialization.JsonPropertyName("x")] string X,
    [property: System.Text.Json.Serialization.JsonPropertyName("y")] string Y,
    [property: System.Text.Json.Serialization.JsonPropertyName("kid")] string Kid,
    [property: System.Text.Json.Serialization.JsonPropertyName("alg")] string Alg,
    [property: System.Text.Json.Serialization.JsonPropertyName("use")] string Use);

public static class ReceiptKeys
{
    public static ReceiptJwk Jwk(Receipts.ReceiptKeyRecord key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new("EC", "P-256", key.X, key.Y, key.KeyId, "ES256", "sig");
    }
}
