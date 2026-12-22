using System.Diagnostics.Metrics;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Fees;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments;

/// <summary><c>Reconciliation</c>: how often open invoices are re-fetched, and when the daily drift report runs (#120, #139).</summary>
public sealed class ReconciliationOptions
{
    public const string SectionName = "Reconciliation";

    /// <summary>How often open invoices are re-fetched.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>An invoice is polled only once it has been unchanged this long, so webhooks get the first go.</summary>
    public TimeSpan MinimumAge { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Invoices re-fetched per pass, oldest change first.</summary>
    public int Batch { get; set; } = 200;

    /// <summary>The time of day (UTC) after which the previous day's drift report runs.</summary>
    public TimeSpan DailyAfter { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>What a drift row says is wrong.</summary>
public static class DriftKinds
{
    /// <summary>The rail reports a state the row doesn't have: a missed webhook on a closed invoice, or a later change.</summary>
    public const string State = "state";

    /// <summary>The row's state isn't the state the ledger last recorded for it.</summary>
    public const string Ledger = "ledger";

    /// <summary>A sale invoice paid into a platform account (project.md P1, §4.6).</summary>
    public const string MisroutedSale = "misrouted-sale";

    /// <summary>A payment to the platform requested from an account that isn't the platform's.</summary>
    public const string MisroutedPlatform = "misrouted-platform";

    /// <summary>The rail couldn't be reached, so the invoice wasn't checked.</summary>
    public const string Unverified = "unverified";
}

/// <summary>One difference the daily comparison found. Insert-only; nothing is changed because of it (invariant 15).</summary>
public sealed class ReconciliationDrift
{
    public long Id { get; set; }

    public DateOnly Day { get; set; }

    public string Rail { get; set; } = "";

    public string Account { get; set; } = "";

    public string ExternalId { get; set; } = "";

    public string OrderRef { get; set; } = "";

    public string Kind { get; set; } = "";

    /// <summary>What was seen, for example <c>Expired → Paid</c>. Holds no buyer data.</summary>
    public string Detail { get; set; } = "";

    public DateTimeOffset RecordedAt { get; set; }
}

/// <summary>A day the drift report finished for.</summary>
public sealed class ReconciliationRun
{
    public DateOnly Day { get; set; }

    public int Invoices { get; set; }

    public int Drift { get; set; }

    public DateTimeOffset CompletedAt { get; set; }
}

internal sealed class ReconciliationDriftConfiguration : IEntityTypeConfiguration<ReconciliationDrift>
{
    public void Configure(EntityTypeBuilder<ReconciliationDrift> entity)
    {
        entity.ToTable("reconciliation_drift");
        entity.HasKey(d => d.Id);
        entity.Property(d => d.Id).UseIdentityAlwaysColumn();
        entity.Property(d => d.Rail).HasMaxLength(32);
        entity.Property(d => d.Account).HasMaxLength(256);
        entity.Property(d => d.ExternalId).HasMaxLength(256);
        entity.Property(d => d.OrderRef).HasMaxLength(128);
        entity.Property(d => d.Kind).HasMaxLength(32);
        entity.Property(d => d.Detail).HasMaxLength(256);
        entity.HasIndex(d => new { d.Day, d.Rail, d.ExternalId, d.Kind }).IsUnique();
    }
}

internal sealed class ReconciliationRunConfiguration : IEntityTypeConfiguration<ReconciliationRun>
{
    public void Configure(EntityTypeBuilder<ReconciliationRun> entity)
    {
        entity.ToTable("reconciliation_runs");
        entity.HasKey(r => r.Day);
    }
}

/// <summary>Counters for the reconciliation alerts (AGENTS.md §7.5).</summary>
public static class ReconciliationMetrics
{
    public const string MeterName = "Freeside.Reconciliation";

    private static readonly Meter _meter = new(MeterName);
    private static readonly Counter<long> _caught = _meter.CreateCounter<long>("freeside.reconciliation.caught", description: "Invoice changes found by polling rather than by a webhook.");
    private static readonly Counter<long> _drift = _meter.CreateCounter<long>("freeside.reconciliation.drift", description: "Differences between the rails and the ledger.");

    internal static void Caught(string rail) => _caught.Add(1, new KeyValuePair<string, object?>("rail", rail));

    internal static void Drift(string kind) => _drift.Add(1, new KeyValuePair<string, object?>("kind", kind));
}

/// <summary>
/// Reconciliation (#120, #139; AGENTS.md §4.6, project.md §4.5 step 5). Webhooks will be missed,
/// so <see cref="PollAsync"/> re-fetches every open invoice through
/// <see cref="PaymentService.RefreshAsync"/>, the same path a webhook takes: a settlement it finds
/// is applied exactly as if the webhook had arrived. LUD-21 invoices are left to
/// <c>LnurlVerifyPoller</c>, which already polls them.
/// <see cref="DriftAsync"/> compares a day's invoices with their rails and the ledger, and with the
/// platform's own accounts (P1). It only reports: drift never moves a payment or grants anything
/// (invariant 15). The rows wait for an operator.
/// </summary>
public sealed partial class PaymentReconciler(
    FreesideDbContext db,
    PaymentService payments,
    IEnumerable<IPaymentRail> rails,
    IOptionsMonitor<ReconciliationOptions> options,
    IOptionsMonitor<PlatformPaymentOptions> platform,
    TimeProvider time,
    ILogger<PaymentReconciler> logger)
{
    public const string Source = "reconcile";

    private static readonly PaymentState[] _open = [PaymentState.AwaitingPayment, PaymentState.PaymentSeen, PaymentState.Confirming];

    /// <summary>One pass over the open invoices. Returns how many it moved.</summary>
    public async Task<int> PollAsync(CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue;
        var before = time.GetUtcNow() - settings.MinimumAge;
        var rows = await db.RailInvoices.AsNoTracking()
            .Where(r => r.Rail != RailId.LnurlVerify.Value && _open.Contains(r.State) && !r.NeedsReview && r.UpdatedAt <= before)
            .OrderBy(r => r.UpdatedAt).ThenBy(r => r.Id)
            .Take(settings.Batch)
            .Select(r => new { r.Rail, r.Account, r.ExternalId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var moved = 0;
        foreach (var row in rows)
        {
            var invoice = new RailInvoiceRef(new RailId(row.Rail), row.Account, row.ExternalId);
            try
            {
                var decision = await payments.RefreshAsync(invoice, Source, null, cancellationToken).ConfigureAwait(false);
                if (decision is { Changed: true })
                {
                    moved++;
                    ReconciliationMetrics.Caught(row.Rail);
                    LogCaught(logger, row.Rail, row.ExternalId, decision.Current, decision.Target);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One unreachable rail or account doesn't stop the others; it is tried next pass.
                LogPollFailed(logger, row.Rail, row.ExternalId, ex.GetType().Name);
            }
        }

        return moved;
    }

    /// <summary>
    /// Compares the invoices created or changed on <paramref name="day"/> (UTC), and every invoice
    /// still open, with their rails, the ledger and the platform's accounts. Records each
    /// difference once and returns the new ones. Safe to run again for the same day.
    /// </summary>
    public async Task<IReadOnlyList<ReconciliationDrift>> DriftAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);
        var invoices = await db.RailInvoices.AsNoTracking()
            .Where(r => r.CreatedAt < end && ((r.CreatedAt >= start) || (r.UpdatedAt >= start && r.UpdatedAt < end) || _open.Contains(r.State)))
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var subjects = invoices.Select(i => $"{i.Rail}:{i.ExternalId}").ToList();
        var ledgerStates = await db.Database.SqlQuery<LedgerState>($"""
            SELECT DISTINCT ON (subject_id) subject_id, next_state
            FROM ledger_entries
            WHERE subject_type = {PaymentService.SubjectType} AND entry_type IN ('payment.created', 'payment.state') AND subject_id = ANY({subjects})
            ORDER BY subject_id, id DESC
            """).ToDictionaryAsync(s => s.SubjectId, s => s.NextState, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);

        var settings = platform.CurrentValue;
        var found = new List<ReconciliationDrift>();
        foreach (var invoice in invoices)
        {
            var key = $"{invoice.Rail}:{invoice.ExternalId}";
            if (ledgerStates.GetValueOrDefault(key) is var recorded && recorded != invoice.State.ToString())
            {
                found.Add(Drift(day, invoice, DriftKinds.Ledger, $"row {invoice.State}, ledger {recorded ?? "none"}"));
            }

            var platformAccount = IsPlatformAccount(invoice, settings);
            if (Guid.TryParseExact(invoice.OrderRef, "N", out _) && platformAccount)
            {
                found.Add(Drift(day, invoice, DriftKinds.MisroutedSale, $"sale in platform account, {invoice.State}"));
            }
            else if (PlatformPayment.TryParseRef(invoice.OrderRef, out _) && !platformAccount)
            {
                found.Add(Drift(day, invoice, DriftKinds.MisroutedPlatform, $"platform payment in another account, {invoice.State}"));
            }

            if (rails.FirstOrDefault(r => r.Id.Value == invoice.Rail) is not { } rail)
            {
                found.Add(Drift(day, invoice, DriftKinds.Unverified, "rail not configured"));
                continue;
            }

            try
            {
                var snapshot = await rail.GetAsync(invoice.Ref, cancellationToken).ConfigureAwait(false);
                var conditions = snapshot.Conditions | (invoice.CancelRequested ? RailInvoiceConditions.CancelledByUs : RailInvoiceConditions.None);
                var decision = PaymentStateMachine.Decide(invoice.State, snapshot with { Conditions = conditions });
                var newReview = decision.NeedsReview && !(invoice.NeedsReview && invoice.ReviewReason == decision.ReviewReason);
                if (decision.Changed || newReview)
                {
                    found.Add(Drift(day, invoice, DriftKinds.State, $"{invoice.State} → {decision.Target}{(decision.NeedsReview ? $" ({decision.ReviewReason})" : "")}"));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                found.Add(Drift(day, invoice, DriftKinds.Unverified, ex.GetType().Name));
            }
        }

        var fresh = new List<ReconciliationDrift>();
        foreach (var drift in found)
        {
            var inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO reconciliation_drift (day, rail, account, external_id, order_ref, kind, detail, recorded_at)
                VALUES ({drift.Day}, {drift.Rail}, {drift.Account}, {drift.ExternalId}, {drift.OrderRef}, {drift.Kind}, {drift.Detail}, {drift.RecordedAt})
                ON CONFLICT (day, rail, external_id, kind) DO NOTHING
                """, cancellationToken).ConfigureAwait(false);
            if (inserted == 0)
            {
                continue;
            }

            fresh.Add(drift);
            ReconciliationMetrics.Drift(drift.Kind);
            if (drift.Kind == DriftKinds.MisroutedSale)
            {
                LogMisroutedSale(logger, drift.Rail, drift.ExternalId, drift.Account);
            }
            else
            {
                LogDrift(logger, drift.Kind, drift.Rail, drift.ExternalId, drift.Detail);
            }
        }

        var completed = time.GetUtcNow();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO reconciliation_runs (day, invoices, drift, completed_at) VALUES ({day}, {invoices.Count}, {found.Count}, {completed})
            ON CONFLICT (day) DO NOTHING
            """, cancellationToken).ConfigureAwait(false);
        return fresh;
    }

    /// <summary>Runs the report for yesterday once <see cref="ReconciliationOptions.DailyAfter"/> has passed, if it hasn't run yet.</summary>
    public async Task<bool> DailyAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        if (now.TimeOfDay < options.CurrentValue.DailyAfter)
        {
            return false;
        }

        var yesterday = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);
        if (await db.Set<ReconciliationRun>().AnyAsync(r => r.Day == yesterday, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await DriftAsync(yesterday, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static bool IsPlatformAccount(RailInvoiceRecord invoice, PlatformPaymentOptions settings) =>
        (!string.IsNullOrWhiteSpace(settings.OnchainStoreId) && invoice.Rail == RailId.BtcpayOnchain.Value && invoice.Account == settings.OnchainStoreId)
        || (!string.IsNullOrWhiteSpace(settings.StrikeAccount) && invoice.Rail == RailId.Strike.Value && string.Equals(invoice.Account, settings.StrikeAccount, StringComparison.OrdinalIgnoreCase));

    private ReconciliationDrift Drift(DateOnly day, RailInvoiceRecord invoice, string kind, string detail) => new()
    {
        Day = day,
        Rail = invoice.Rail,
        Account = invoice.Account,
        ExternalId = invoice.ExternalId,
        OrderRef = invoice.OrderRef,
        Kind = kind,
        Detail = detail.Length <= 256 ? detail : detail[..256],
        RecordedAt = time.GetUtcNow(),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reconciliation moved {Rail} invoice {InvoiceId} from {From} to {To}: its webhook was missed or late.")]
    private static partial void LogCaught(ILogger logger, string rail, string invoiceId, PaymentState from, PaymentState to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reconciliation couldn't re-fetch {Rail} invoice {InvoiceId} ({ErrorType}); trying again next pass.")]
    private static partial void LogPollFailed(ILogger logger, string rail, string invoiceId, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reconciliation drift ({Kind}) on {Rail} invoice {InvoiceId}: {Detail}. Needs an operator.")]
    private static partial void LogDrift(ILogger logger, string kind, string rail, string invoiceId, string detail);

    [LoggerMessage(Level = LogLevel.Critical, Message = "A sale invoice ({Rail} {InvoiceId}) pays into the platform's account {Account}. P1 breach: stop and investigate.")]
    private static partial void LogMisroutedSale(ILogger logger, string rail, string invoiceId, string account);

    private sealed record LedgerState(string SubjectId, string? NextState);
}

/// <summary>Polls open invoices every <see cref="ReconciliationOptions.PollInterval"/> and runs the daily drift report.</summary>
internal sealed partial class ReconciliationService(IServiceScopeFactory scopes, IOptionsMonitor<ReconciliationOptions> options, TimeProvider time, ILogger<ReconciliationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var reconciler = scope.ServiceProvider.GetRequiredService<PaymentReconciler>();
                await reconciler.PollAsync(stoppingToken).ConfigureAwait(false);
                await reconciler.DailyAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.PollInterval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Reconciliation failed; trying again next interval.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public static class ReconciliationServiceCollectionExtensions
{
    /// <summary><see cref="PaymentReconciler"/>; with <paramref name="worker"/>, the polling service. Requires the payment rails.</summary>
    public static IServiceCollection AddFreesideReconciliation(this IServiceCollection services, bool worker = false)
    {
        services.AddOptions<ReconciliationOptions>().BindConfiguration(ReconciliationOptions.SectionName)
            .Validate(o => o.PollInterval > TimeSpan.Zero && o.MinimumAge >= TimeSpan.Zero && o.Batch > 0, "Reconciliation:PollInterval and Batch must be positive.")
            .Validate(o => o.DailyAfter >= TimeSpan.Zero && o.DailyAfter < TimeSpan.FromDays(1), "Reconciliation:DailyAfter must be a time of day.")
            .ValidateOnStart();
        services.AddOptions<PlatformPaymentOptions>().BindConfiguration(PlatformPaymentOptions.SectionName);
        services.TryAddScoped<PaymentReconciler>();
        if (worker)
        {
            services.AddHostedService<ReconciliationService>();
        }

        return services;
    }
}
