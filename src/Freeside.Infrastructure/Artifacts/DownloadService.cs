using Freeside.Core.Artifacts;
using Freeside.Core.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Artifacts;

public enum DownloadRefusal
{
    /// <summary>No entitlement to this build (or no such build): indistinguishable on purpose.</summary>
    NotOwned = 1,

    /// <summary>Owned, but frozen while a refund or review finishes.</summary>
    Frozen = 2,

    RateLimited = 3,

    /// <summary>The build's bytes are blocked as confirmed malware (ADR 0016).</summary>
    Blocked = 5,

    /// <summary>No artifact store is configured.</summary>
    Unavailable = 4,
}

public sealed record DownloadDecision(Uri? Url, DownloadRefusal? Refusal);

/// <summary>
/// Hands out a build's download URL (#101; AGENTS.md §5.2) only to a holder with an active
/// entitlement to its title and version. Each URL is logged against the entitlement, and an
/// entitlement gets at most <see cref="ArtifactOptions.DownloadsPerHour"/> of them an hour.
/// What the title or developer is doing now never matters (P3).
/// </summary>
public sealed partial class DownloadService(
    FreesideDbContext db,
    Core.Persistence.IUnitOfWork unitOfWork,
    IServiceProvider services,
    IOptionsMonitor<ArtifactOptions> options,
    TimeProvider time,
    ILogger<DownloadService> logger)
{
    public async Task<DownloadDecision> AuthorizeAsync(IReadOnlyCollection<EntitlementHolder> holders, Guid buildId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(holders);
        var build = await db.Builds.AsNoTracking().SingleOrDefaultAsync(b => b.Id == buildId, cancellationToken).ConfigureAwait(false);
        if (build is null || holders.Count == 0)
        {
            return new(null, DownloadRefusal.NotOwned);
        }

        var accounts = holders.Where(h => h.Kind == HolderKind.Account).Select(h => h.Id).ToList();
        var tokens = holders.Where(h => h.Kind == HolderKind.ClaimToken).Select(h => h.Id).ToList();
        var entitlements = await db.Entitlements.AsNoTracking()
            .Where(e => e.TitleId == build.TitleId
                && (e.VersionScope == OrderLine.AllVersions || e.VersionScope == build.Version)
                && ((e.HolderKind == HolderKind.Account && accounts.Contains(e.HolderId))
                    || (e.HolderKind == HolderKind.ClaimToken && tokens.Contains(e.HolderId))))
            .Select(e => new { e.Id, e.Status })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var active = entitlements.Where(e => e.Status == EntitlementStatus.Active).Select(e => e.Id).ToList();
        if (active.Count == 0)
        {
            return new(null, entitlements.Any(e => e.Status == EntitlementStatus.Frozen) ? DownloadRefusal.Frozen : DownloadRefusal.NotOwned);
        }

        if (services.GetService<IArtifactStore>() is not { } store)
        {
            LogNoStore(logger);
            return new(null, DownloadRefusal.Unavailable);
        }

        var settings = options.CurrentValue;
        var now = time.GetUtcNow();
        var since = now - TimeSpan.FromHours(1);
        var recent = await db.Downloads.AsNoTracking()
            .Where(d => active.Contains(d.EntitlementId) && d.CreatedAt >= since)
            .GroupBy(d => d.EntitlementId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Use the copy with the most room left, so buying twice never lowers the limit.
        var entitlementId = active.OrderBy(id => recent.FirstOrDefault(r => r.Key == id)?.Count ?? 0).First();
        if ((recent.FirstOrDefault(r => r.Key == entitlementId)?.Count ?? 0) >= settings.DownloadsPerHour)
        {
            LogRateLimited(logger, entitlementId);
            Observability.RateLimitMetrics.Rejected("downloads-per-entitlement");
            return new(null, DownloadRefusal.RateLimited);
        }

        // Under the build's lock, so a developer can't withdraw it between this check and the
        // download being recorded (#103): a build anyone downloaded is kept for good.
        var orderId = await db.Entitlements.AsNoTracking().Where(e => e.Id == entitlementId).Select(e => e.OrderId).SingleAsync(cancellationToken).ConfigureAwait(false);
        var correlationId = orderId is { } id
            ? await db.Orders.AsNoTracking().Where(o => o.Id == id).Select(o => o.CorrelationId).SingleAsync(cancellationToken).ConfigureAwait(false)
            : "claim-" + entitlementId.ToString("N");
        using var correlation = Observability.Correlation.Begin(logger, correlationId);

        // The malware block (#249, ADR 0016) takes the same lock, so it can't race a download either.
        var withdrawn = false;
        var blocked = false;
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                await Catalog.BuildRetention.LockAsync(db, build.Id, ct).ConfigureAwait(false);
                withdrawn = (await Catalog.BuildRetention.WithdrawnAsync(db, [build.Id], ct).ConfigureAwait(false)).Count > 0;
                blocked = (await Operations.Takedowns.BlockedAsync(db, [build.ArtifactSha256], ct).ConfigureAwait(false)).Count > 0;
                if (!withdrawn && !blocked)
                {
                    db.Downloads.Add(new DownloadRecord { EntitlementId = entitlementId, BuildId = build.Id, CreatedAt = now, CorrelationId = correlationId });
                }
            },
            cancellationToken).ConfigureAwait(false);
        if (blocked)
        {
            return new(null, DownloadRefusal.Blocked);
        }

        if (withdrawn)
        {
            return new(null, DownloadRefusal.NotOwned);
        }

        var url = await store.GetDownloadUrlAsync(new ArtifactRef(build.ArtifactSha256, build.FileName), settings.UrlLifetime, cancellationToken).ConfigureAwait(false);
        Observability.PaymentMetrics.Download(build.SizeBytes);
        LogIssued(logger, entitlementId, build.Id);
        return new(url, null);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Download URL issued for entitlement {EntitlementId}, build {BuildId}.")]
    private static partial void LogIssued(ILogger logger, Guid entitlementId, Guid buildId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Download refused: no artifact store is configured (Artifacts:Adapter).")]
    private static partial void LogNoStore(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Downloads for entitlement {EntitlementId} hit the hourly limit.")]
    private static partial void LogRateLimited(ILogger logger, Guid entitlementId);
}

public static class ArtifactServiceCollectionExtensions
{
    /// <summary>
    /// Downloads (#101): <see cref="DownloadService"/>, and the artifact store chosen by
    /// <c>Artifacts:Adapter</c>. Requires the database and Data Protection.
    /// </summary>
    public static IServiceCollection AddFreesideArtifacts(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<ArtifactOptions>().BindConfiguration(ArtifactOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ArtifactOptions>, ArtifactOptionsValidator>();
        services.AddScoped<DownloadService>();
        switch (configuration[$"{ArtifactOptions.SectionName}:Adapter"])
        {
            case ArtifactOptions.R2Adapter:
                services.AddSingleton<IArtifactStore, R2ArtifactStore>();
                break;
            case ArtifactOptions.FakeAdapter:
                Core.Fakes.FakeServiceCollectionExtensions.AddFake<IArtifactStore, FakeArtifactStore>(services);
                services.AddSingleton(provider => (FakeArtifactStore)provider.GetRequiredService<IArtifactStore>());
                break;
        }

        return services;
    }

    /// <summary>
    /// Promotion's write side (#108), for the worker: <see cref="IArtifactPublisher"/> by
    /// <c>Artifacts:Adapter</c>. R2 needs the write token; without it, nothing is promoted.
    /// </summary>
    public static IServiceCollection AddFreesideArtifactPublishing(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<ArtifactOptions>().BindConfiguration(ArtifactOptions.SectionName).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ArtifactOptions>, ArtifactOptionsValidator>());
        switch (configuration[$"{ArtifactOptions.SectionName}:Adapter"])
        {
            case ArtifactOptions.R2Adapter when !string.IsNullOrWhiteSpace(configuration[$"{ArtifactOptions.SectionName}:R2:WriteAccessKeyId"]):
                services.AddSingleton<IArtifactPublisher, R2ArtifactPublisher>();
                break;
            case ArtifactOptions.FakeAdapter:
                Core.Fakes.FakeServiceCollectionExtensions.AddFake<IArtifactPublisher, FakeArtifactStore>(services);
                break;
        }

        return services;
    }
}
