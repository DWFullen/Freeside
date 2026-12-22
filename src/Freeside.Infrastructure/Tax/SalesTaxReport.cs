using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Freeside.Infrastructure.Tax;

/// <summary>One state's economic-nexus threshold. Either measure, or both; null means not measured.</summary>
public sealed class StateThreshold
{
    public long? SalesUsdMinor { get; set; }

    public int? Transactions { get; set; }
}

/// <summary>
/// <c>Tax</c>: thresholds per buyer state (#116; project.md §6). Indiana's $100,000 is built in
/// (Documented); others are added with counsel. Alerts fire at each of <see cref="AlertPercents"/>.
/// </summary>
public sealed class TaxOptions
{
    public const string SectionName = "Tax";

    public Dictionary<string, StateThreshold> Thresholds { get; set; } = new(StringComparer.Ordinal)
    {
        ["IN"] = new StateThreshold { SalesUsdMinor = 10_000_000 },
    };

    public int[] AlertPercents { get; set; } = [50, 75, 90, 100];

    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromHours(24);
}

/// <summary>A year of sales into one buyer state, from the ledger.</summary>
/// <param name="GeoElsewhere">Orders whose IP placed the buyer in another US state than they declared (#97).</param>
public sealed record StateSales(string State, int Orders, long GrossUsdMinor, long RefundedUsdMinor, int GeoElsewhere)
{
    public long NetUsdMinor => GrossUsdMinor - RefundedUsdMinor;
}

/// <summary>A threshold level a state reached, recorded once per state, year and level.</summary>
public sealed class TaxThresholdAlert
{
    public long Id { get; set; }

    public string State { get; set; } = "";

    public int Year { get; set; }

    public int Percent { get; set; }

    public long GrossUsdMinor { get; set; }

    public int Orders { get; set; }

    public DateTimeOffset At { get; set; }
}

internal sealed class TaxThresholdAlertConfiguration : IEntityTypeConfiguration<TaxThresholdAlert>
{
    public void Configure(EntityTypeBuilder<TaxThresholdAlert> entity)
    {
        entity.ToTable("tax_threshold_alerts");
        entity.HasKey(a => a.Id);
        entity.Property(a => a.Id).UseIdentityAlwaysColumn();
        entity.Property(a => a.State).HasMaxLength(2).IsFixedLength();
        entity.HasIndex(a => new { a.State, a.Year, a.Percent }).IsUnique();
    }
}

/// <summary>
/// Gross sales per buyer state per calendar year (#116; project.md §6, D7), for economic-nexus
/// thresholds. A sale counts in the year its order first reached Paid in the ledger, under the
/// buyer's declared state (which sources the tax); refunds completed in the year are shown beside
/// it. Thresholds are checked on gross sales, the conservative measure. Collecting tax after a
/// threshold (D7) is not built: it waits for counsel.
/// </summary>
public sealed partial class SalesTaxReport(FreesideDbContext db, IOptionsMonitor<TaxOptions> options, TimeProvider time, ILogger<SalesTaxReport> logger)
{
    public async Task<IReadOnlyList<StateSales>> ForYearAsync(int year, CancellationToken cancellationToken = default)
    {
        var start = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddYears(1);
        var rows = await db.Database.SqlQuery<Row>($"""
            WITH paid AS (
                SELECT l.subject_id, min(l.occurred_at) AS paid_at
                FROM ledger_entries l
                WHERE l.subject_type = 'order' AND l.entry_type = 'order.state' AND l.next_state IN ('Paid', 'PaidLate')
                GROUP BY l.subject_id
            ),
            sales AS (
                SELECT o.buyer_us_state AS state, count(*) AS orders, sum(o.usd_minor) AS gross,
                       count(*) FILTER (WHERE o.geo_region IS NOT NULL AND o.geo_region <> o.buyer_us_state) AS elsewhere
                FROM paid p JOIN orders o ON o.id::text = p.subject_id
                WHERE p.paid_at >= {start} AND p.paid_at < {end}
                GROUP BY o.buyer_us_state
            ),
            refunds AS (
                SELECT o.buyer_us_state AS state, sum(rr.usd_minor) AS refunded
                FROM ledger_entries l
                JOIN refund_requests rr ON rr.id::text = l.subject_id
                JOIN entitlements e ON e.id = rr.entitlement_id
                JOIN orders o ON o.id = e.order_id
                WHERE l.subject_type = 'refund' AND l.entry_type = 'refund.completed' AND l.occurred_at >= {start} AND l.occurred_at < {end}
                GROUP BY o.buyer_us_state
            )
            SELECT coalesce(s.state, r.state) AS state, coalesce(s.orders, 0)::int AS orders,
                   coalesce(s.gross, 0)::bigint AS gross_usd_minor, coalesce(r.refunded, 0)::bigint AS refunded_usd_minor,
                   coalesce(s.elsewhere, 0)::int AS geo_elsewhere
            FROM sales s FULL JOIN refunds r ON r.state = s.state
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new StateSales(r.State, r.Orders, r.GrossUsdMinor, r.RefundedUsdMinor, r.GeoElsewhere)).OrderByDescending(r => r.GrossUsdMinor).ThenBy(r => r.State, StringComparer.Ordinal)];
    }

    /// <summary>Records and reports every threshold level newly reached this year. Returns the new alerts.</summary>
    public async Task<IReadOnlyList<TaxThresholdAlert>> CheckAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var year = now.UtcDateTime.Year;
        var settings = options.CurrentValue;
        var sales = (await ForYearAsync(year, cancellationToken).ConfigureAwait(false)).ToDictionary(s => s.State, StringComparer.Ordinal);
        var raised = await db.Set<TaxThresholdAlert>().AsNoTracking().Where(a => a.Year == year)
            .Select(a => new { a.State, a.Percent }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var fresh = new List<TaxThresholdAlert>();
        foreach (var (state, threshold) in settings.Thresholds)
        {
            var s = sales.GetValueOrDefault(state) ?? new StateSales(state, 0, 0, 0, 0);
            var percent = Math.Max(
                threshold.SalesUsdMinor is > 0 and var limit ? s.GrossUsdMinor * 100 / limit : 0,
                threshold.Transactions is > 0 and var count ? s.Orders * 100L / count : 0);
            foreach (var level in settings.AlertPercents.Where(l => l <= percent && !raised.Any(r => r.State == state && r.Percent == l)))
            {
                var alert = new TaxThresholdAlert { State = state, Year = year, Percent = level, GrossUsdMinor = s.GrossUsdMinor, Orders = s.Orders, At = now };
                db.Add(alert);
                try
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                {
                    db.Entry(alert).State = EntityState.Detached;
                    continue;
                }

                LogThreshold(logger, state, level, year, s.GrossUsdMinor, s.Orders);
                fresh.Add(alert);
            }
        }

        return fresh;
    }

    // Error level so the operator's alert rules page someone: counsel must be consulted before a
    // threshold is crossed (project.md §6).
    [LoggerMessage(Level = LogLevel.Error, Message = "Sales into {State} reached {Percent}% of its {Year} economic-nexus threshold: {GrossUsdMinor} cents over {Orders} orders. Consult counsel.")]
    private static partial void LogThreshold(ILogger logger, string state, int percent, int year, long grossUsdMinor, int orders);

    private sealed record Row(string State, int Orders, long GrossUsdMinor, long RefundedUsdMinor, int GeoElsewhere);
}

/// <summary>Checks the thresholds in the worker every <see cref="TaxOptions.CheckInterval"/>.</summary>
internal sealed partial class SalesTaxThresholdService(IServiceScopeFactory scopes, IOptionsMonitor<TaxOptions> options, TimeProvider time, ILogger<SalesTaxThresholdService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SalesTaxReport>().CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.CheckInterval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The sales-tax threshold check failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public static class TaxServiceCollectionExtensions
{
    public static IServiceCollection AddFreesideSalesTaxReport(this IServiceCollection services, bool worker = false)
    {
        services.AddOptions<TaxOptions>().BindConfiguration(TaxOptions.SectionName)
            .Validate(o => o.Thresholds.All(t => t.Key.Length == 2 && t.Key.All(char.IsAsciiLetterUpper) && (t.Value.SalesUsdMinor is > 0 || t.Value.Transactions is > 0)), "Tax:Thresholds keys are two-letter states, each with a positive SalesUsdMinor or Transactions.")
            .Validate(o => o.AlertPercents.Length > 0 && o.AlertPercents.All(p => p is > 0 and <= 100), "Tax:AlertPercents must be between 1 and 100.")
            .ValidateOnStart();
        services.TryAddScoped<SalesTaxReport>();
        if (worker)
        {
            services.AddHostedService<SalesTaxThresholdService>();
        }

        return services;
    }
}
