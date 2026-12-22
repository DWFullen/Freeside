using Freeside.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Catalog;

/// <summary>
/// Who sees what in browsing, search and store pages (#73; content-standards.md §5): a title is
/// visible when it is listed and its developer hasn't closed. Mature titles need the viewer's age
/// attestation (D15). Adult titles are held and never shown until adult titles open (ADR 0009).
/// A paused developer's titles stay visible with purchase disabled (#69).
/// </summary>
public static class CatalogVisibility
{
    /// <summary>The listed titles a viewer may see.</summary>
    public static IQueryable<Title> Visible(FreesideDbContext db, bool ageAttested)
    {
        ArgumentNullException.ThrowIfNull(db);
        var titles = db.Titles.AsNoTracking()
            .Where(t => t.Status == TitleStatus.Listed && t.Classification != ContentClassification.Adult)
            .Where(t => db.Developers.Any(d => d.Id == t.DeveloperId && d.Status != DeveloperStatus.Closed));
        return ageAttested ? titles : titles.Where(t => t.Classification == ContentClassification.General);
    }

    /// <summary>Whether a viewer may open the store page of a title in this state (#70).</summary>
    public static bool NeedsAgeGate(Title title)
    {
        ArgumentNullException.ThrowIfNull(title);
        return title.Classification != ContentClassification.General;
    }
}

/// <summary>The adult share of listed titles, in basis points, and the holding queue (#73; content-standards.md §5.4).</summary>
public sealed record AdultShare(int ListedTitles, int ListedAdult, int Held, int Bps)
{
    /// <summary>15%: alert the operator and counsel.</summary>
    public const int AlertBps = 1_500;

    /// <summary>20%: verified age checks must be ready to switch on.</summary>
    public const int ReadyBps = 2_000;

    /// <summary>25%: verified age checks must be on before more adult titles are listed.</summary>
    public const int EnforceBps = 2_500;

    public static AdultShare Of(int listed, int listedAdult, int held) =>
        new(listed, listedAdult, held, listed == 0 ? 0 : (int)(listedAdult * 10_000L / listed));

    /// <summary>The action content-standards.md §5.4 calls for at this share, or null below the first threshold.</summary>
    public string? Action => Bps switch
    {
        >= EnforceBps => "Verified age checks must be on for adult titles in every state that requires them before any more adult titles are listed.",
        >= ReadyBps => "Verified age checks must be ready to switch on.",
        >= AlertBps => "Alert the operator and counsel.",
        _ => null,
    };
}

public static class CatalogMetrics
{
    public static async Task<AdultShare> AdultShareAsync(FreesideDbContext db, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var counts = await db.Titles.AsNoTracking()
            .GroupBy(t => new { t.Status, Adult = t.Classification == ContentClassification.Adult })
            .Select(g => new { g.Key.Status, g.Key.Adult, Count = g.Count() })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var listed = counts.Where(c => c.Status == TitleStatus.Listed).Sum(c => c.Count);
        var listedAdult = counts.Where(c => c.Status == TitleStatus.Listed && c.Adult).Sum(c => c.Count);
        var held = counts.Where(c => c.Status == TitleStatus.Held).Sum(c => c.Count);
        return AdultShare.Of(listed, listedAdult, held);
    }
}

/// <summary>
/// Measures the adult share daily in the worker and logs it; at each threshold the log is an
/// error that the operator's alert rules pick up (content-standards.md §5.4). Metrics export
/// comes with #121.
/// </summary>
internal sealed partial class AdultShareMonitor(IServiceScopeFactory scopes, TimeProvider time, ILogger<AdultShareMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var share = await CatalogMetrics.AdultShareAsync(scope.ServiceProvider.GetRequiredService<FreesideDbContext>(), stoppingToken).ConfigureAwait(false);
                if (share.Action is { } action)
                {
                    LogThreshold(logger, share.Bps, share.ListedAdult, share.ListedTitles, action);
                }
                else
                {
                    LogShare(logger, share.Bps, share.ListedAdult, share.ListedTitles, share.Held);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(TimeSpan.FromDays(1), time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Adult share {Bps} bps ({Adult} of {Listed} listed titles); {Held} held.")]
    private static partial void LogShare(ILogger logger, int bps, int adult, int listed, int held);

    [LoggerMessage(Level = LogLevel.Error, Message = "Adult share threshold reached: {Bps} bps ({Adult} of {Listed} listed titles). {Action}")]
    private static partial void LogThreshold(ILogger logger, int bps, int adult, int listed, string action);

    [LoggerMessage(Level = LogLevel.Error, Message = "The adult share measurement failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
