using System.Security.Cryptography;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Onboarding;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Onboarding;
using Freeside.Infrastructure.Orders;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Freeside.Infrastructure.Operations;

/// <summary>What a review item is about. Each kind keeps its own state; the queue only gathers them.</summary>
public enum ReviewKind
{
    Application = 1,
    Order = 2,
    Uploads = 3,
    SalesPause = 4,
    PayoutLock = 5,
    Drift = 6,
    PlatformPayment = 7,
    TitleSample = 8,
    TitleName = 9,
    Dmca = 10,
    Standing = 11,
}

/// <summary>An operator's answer to an item. Which ones apply depends on the kind (<see cref="ReviewItem.Actions"/>).</summary>
public enum ReviewAction
{
    Approve = 1,
    Reject = 2,
    Accept = 3,
    Revoke = 4,
    Close = 5,
    End = 6,
    Unlock = 7,
    Acknowledge = 8,
    CourtAction = 9,
    Withdraw = 10,
}

/// <summary>One thing waiting for an operator. <see cref="Key"/> names it within its kind.</summary>
public sealed record ReviewItem(ReviewKind Kind, string Key, string Subject, string Detail, DateTimeOffset Since, IReadOnlyList<ReviewAction> Actions);

/// <summary>An answer to a drift row or a title sample, the two kinds with no state of their own. Insert-only.</summary>
public sealed class ReviewAnswer
{
    public long Id { get; set; }

    public ReviewKind Kind { get; set; }

    public string Key { get; set; } = "";

    public ReviewAction Action { get; set; }

    public string OperatorId { get; set; } = "";

    public string Reason { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>A listed title picked at random for a human look (project.md §5, limits of automation). Insert-only.</summary>
public sealed class TitleReviewSample
{
    public Guid TitleId { get; set; }

    public DateTimeOffset SampledAt { get; set; }
}

internal sealed class ReviewResolutionConfiguration : IEntityTypeConfiguration<ReviewAnswer>
{
    public void Configure(EntityTypeBuilder<ReviewAnswer> entity)
    {
        entity.ToTable("review_resolutions");
        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).UseIdentityAlwaysColumn();
        entity.Property(r => r.Kind).HasConversion<string>().HasMaxLength(32);
        entity.Property(r => r.Action).HasConversion<string>().HasMaxLength(32);
        entity.Property(r => r.Key).HasMaxLength(128);
        entity.Property(r => r.OperatorId).HasMaxLength(64);
        entity.Property(r => r.Reason).HasMaxLength(LedgerEntry.MaxReasonLength);
        entity.HasIndex(r => new { r.Kind, r.Key }).IsUnique();
    }
}

internal sealed class TitleReviewSampleConfiguration : IEntityTypeConfiguration<TitleReviewSample>
{
    public void Configure(EntityTypeBuilder<TitleReviewSample> entity)
    {
        entity.ToTable("title_review_samples");
        entity.HasKey(s => s.TitleId);
    }
}

/// <summary>A review item that can't take the action asked, or no longer exists. The message is safe to show the operator.</summary>
public sealed class ReviewRefusedException(string message) : Exception(message);

/// <summary><c>Operators</c>: who may use the operator console (#80).</summary>
public sealed class OperatorOptions
{
    public const string SectionName = "Operators";

    /// <summary>
    /// PLACEHOLDER(operator-accounts): the accounts allowed in, from configuration (app settings through Terraform),
    /// never from the database, so a database write can't make anyone an operator.
    /// </summary>
    public List<Guid> AccountIds { get; set; } = [];

    /// <summary>Share of newly listed titles sampled for a human look, in basis points (project.md §5).</summary>
    public int TitleSampleBps { get; set; } = 1_000;

    public TimeSpan SampleInterval { get; set; } = TimeSpan.FromHours(1);

    public bool IsOperator(Guid accountId) => accountId != Guid.Empty && AccountIds.Contains(accountId);
}

/// <summary>
/// The human review queue (#80; project.md §5, AGENTS.md invariant 15): one list over every place
/// that waits for a person, and one way to answer each. Each answer goes through the owning
/// service, which writes the operator's identity and reason to the ledger; the queue adds no
/// state of its own except answers to drift rows and title samples.
/// </summary>
public sealed partial class OperatorReviews(
    FreesideDbContext db,
    IServiceProvider services,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    TimeProvider time,
    ILogger<OperatorReviews> logger)
{
    public const string SubjectType = "review";

    public async Task<IReadOnlyList<ReviewItem>> ListAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<ReviewItem>();
        var names = await db.Developers.AsNoTracking().ToDictionaryAsync(d => d.Id, d => d.DisplayName, cancellationToken).ConfigureAwait(false);
        string Dev(Guid id) => names.GetValueOrDefault(id) ?? id.ToString("D");

        foreach (var a in await db.Set<DeveloperApplication>().AsNoTracking().Where(a => a.Status == ApplicationStatus.InReview).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new(ReviewKind.Application, a.Id.ToString("D"), $"{a.DisplayName} ({a.Slug}, {a.Site})", "Flagged: " + string.Join(", ", a.ReviewReasons), a.SubmittedAt ?? a.CreatedAt, [ReviewAction.Approve, ReviewAction.Reject]));
        }

        foreach (var o in await db.Orders.AsNoTracking().Where(o => o.NeedsReview).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new(ReviewKind.Order, o.Id.ToString("D"), $"Order for {Dev(o.DeveloperId)}, {o.Usd}", $"{o.State}: {o.ReviewReason}", o.UpdatedAt, [ReviewAction.Accept, ReviewAction.Revoke]));
        }

        foreach (var p in await db.PlatformPayments.AsNoTracking().Where(p => p.State == PlatformPaymentState.Review).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            // No action here yet: follow the runbook, then the rail's next state settles it.
            items.Add(new(ReviewKind.PlatformPayment, p.Id.ToString("D"), $"{p.Purpose} from {Dev(p.DeveloperId)}, {p.Usd}", p.ReviewReason ?? "", p.UpdatedAt, []));
        }

        foreach (var row in await OpenLedgerItemsAsync(UploadReviews.SubjectType, UploadReviews.Opened, UploadReviews.Closed, byState: false, cancellationToken).ConfigureAwait(false))
        {
            items.Add(new(ReviewKind.Uploads, row.SubjectId, $"Uploads from {Dev(Guid.Parse(row.SubjectId))}", row.Reason ?? "", row.OccurredAt, [ReviewAction.Close]));
        }

        foreach (var row in await OpenLedgerItemsAsync(SalesPauses.SubjectType, SalesPauses.Started, SalesPauses.Ended, byState: true, cancellationToken).ConfigureAwait(false))
        {
            // Only the reasons a person ends; the others end themselves when the cause is fixed.
            if (row.NextState is PauseReasons.RefundStrikes or PauseReasons.UnauthorizedReturn or PauseReasons.RepeatInfringer)
            {
                items.Add(new(ReviewKind.SalesPause, $"{row.SubjectId}:{row.NextState}", $"Sales paused for {Dev(Guid.Parse(row.SubjectId))}", $"{row.NextState}: {row.Reason}", row.OccurredAt, [ReviewAction.End]));
            }
        }

        foreach (var row in await OpenLedgerItemsAsync(DeveloperStanding.SubjectType, DeveloperStanding.Flagged, DeveloperStanding.Cleared, byState: true, cancellationToken).ConfigureAwait(false))
        {
            // Asks for a look only; sales carry on (#81). Close once the developer has been dealt with.
            items.Add(new(ReviewKind.Standing, $"{row.SubjectId}:{row.NextState}", $"{Dev(Guid.Parse(row.SubjectId))} crossed a monitoring threshold", $"{row.NextState}: {row.Reason}", row.OccurredAt, [ReviewAction.Close]));
        }

        foreach (var row in await OpenLedgerItemsAsync(PayoutConfigs.SubjectType, PayoutConfigs.ChangesLocked, PayoutConfigs.ChangesUnlocked, byState: false, cancellationToken).ConfigureAwait(false))
        {
            items.Add(new(ReviewKind.PayoutLock, row.SubjectId, $"Payout changes locked for {(Guid.TryParse(row.SubjectId, out var dev) ? Dev(dev) : row.SubjectId)}", row.Reason ?? "", row.OccurredAt, [ReviewAction.Unlock]));
        }

        var curation = await OpenLedgerItemsAsync(Catalog.TitleCuration.SubjectType, Catalog.TitleCuration.Flagged, [Catalog.TitleCuration.Cleared, Catalog.TitleCuration.Rejected], cancellationToken).ConfigureAwait(false);
        if (curation.Count > 0)
        {
            var ids = curation.Select(c => Guid.Parse(c.SubjectId)).ToList();
            var titles = await db.Titles.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken).ConfigureAwait(false);
            foreach (var row in curation)
            {
                // Only while the title still has the name that was flagged.
                if (titles.GetValueOrDefault(Guid.Parse(row.SubjectId)) is { } t && Catalog.TitleCuration.Normalize(t.Name) == row.NextState)
                {
                    items.Add(new(ReviewKind.TitleName, row.SubjectId, $"{t.Name} by {Dev(t.DeveloperId)}", row.Reason ?? "", row.OccurredAt, [ReviewAction.Approve, ReviewAction.Reject]));
                }
            }
        }

        foreach (var n in await services.GetRequiredService<Dmca.DmcaNotices>().OpenAsync(cancellationToken).ConfigureAwait(false))
        {
            var titleName = await db.Titles.AsNoTracking().Where(t => t.Id == n.TitleId).Select(t => t.Name).SingleAsync(cancellationToken).ConfigureAwait(false);
            items.Add(n.Status == Dmca.DmcaStatus.Received
                ? new(ReviewKind.Dmca, n.Id.ToString("D"), $"DMCA notice: {titleName} by {Dev(n.DeveloperId)}", $"From {n.ComplainantName}. Work: {n.Work} Material: {n.Material} Signed: {n.Signature}. Accept upholds it (off sale); Reject if an element of 17 U.S.C. § 512(c)(3) is missing.", n.ReceivedAt, [ReviewAction.Accept, ReviewAction.Reject, ReviewAction.Withdraw])
                : new(ReviewKind.Dmca, n.Id.ToString("D"), $"DMCA counter-notice: {titleName} by {Dev(n.DeveloperId)}", $"Back on sale after {n.ReinstateAfter:yyyy-MM-dd} unless the complainant reports a court action.", n.UpdatedAt, [ReviewAction.CourtAction, ReviewAction.Withdraw]));
        }

        var answered = (await db.Set<ReviewAnswer>().AsNoTracking()
            .Where(r => r.Kind == ReviewKind.Drift || r.Kind == ReviewKind.TitleSample)
            .Select(r => new { r.Kind, r.Key })
            .ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(r => $"{r.Kind}:{r.Key}").ToHashSet(StringComparer.Ordinal);
        var drifts = await db.Set<ReconciliationDrift>().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var d in drifts.Where(d => !answered.Contains($"{ReviewKind.Drift}:{d.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)}")))
        {
            items.Add(new(ReviewKind.Drift, d.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{d.Rail} invoice {d.ExternalId} ({d.Day:yyyy-MM-dd})", $"{d.Kind}: {d.Detail}", d.RecordedAt, [ReviewAction.Acknowledge]));
        }

        var samples = await db.Set<TitleReviewSample>().AsNoTracking()
            .Join(db.Titles.AsNoTracking(), s => s.TitleId, t => t.Id, (s, t) => new { s.SampledAt, t.Id, t.Name, t.DeveloperId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var s in samples.Where(s => !answered.Contains($"{ReviewKind.TitleSample}:{s.Id:D}")))
        {
            items.Add(new(ReviewKind.TitleSample, s.Id.ToString("D"), $"{s.Name} by {Dev(s.DeveloperId)}", "Random sample: check the store page and builds match the standards and the developer's ownership claim.", s.SampledAt, [ReviewAction.Approve, ReviewAction.Acknowledge]));
        }

        return [.. items.OrderBy(i => i.Since)];
    }

    /// <summary>Answers one item through its owning service. The operator ID and reason reach the ledger.</summary>
    public async Task ResolveAsync(ReviewKind kind, string key, ReviewAction action, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorId);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ReviewRefusedException("Give a reason. It goes on the ledger with your name.");
        }

        reason = reason.Trim();
        if (reason.Length > LedgerEntry.MaxReasonLength)
        {
            reason = reason[..LedgerEntry.MaxReasonLength];
        }

        var item = (await ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(i => i.Kind == kind && i.Key == key)
            ?? throw new ReviewRefusedException("That item isn't waiting for review any more.");
        if (!item.Actions.Contains(action))
        {
            throw new ReviewRefusedException($"{action} doesn't apply to this item.");
        }

        switch (kind)
        {
            case ReviewKind.Application when action == ReviewAction.Approve:
                await services.GetRequiredService<DeveloperApplications>().ApproveAsync(Guid.Parse(key), operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.Application:
                await services.GetRequiredService<DeveloperApplications>().RejectAsync(Guid.Parse(key), operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.Order:
                await services.GetRequiredService<OrderService>().ResolveReviewAsync(
                    Guid.Parse(key), action == ReviewAction.Accept ? Orders.ReviewResolution.Accept : Orders.ReviewResolution.Revoke, operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.Uploads:
                await services.GetRequiredService<UploadReviews>().CloseAsync(Guid.Parse(key), operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.SalesPause:
                var split = key.IndexOf(':', StringComparison.Ordinal);
                await services.GetRequiredService<SalesPauses>().EndAsync(Guid.Parse(key[..split]), key[(split + 1)..], reason, operatorId, $"review-{Guid.NewGuid():N}", cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.Standing:
                var at = key.IndexOf(':', StringComparison.Ordinal);
                await services.GetRequiredService<DeveloperStanding>().ClearAsync(Guid.Parse(key[..at]), key[(at + 1)..], operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.PayoutLock:
                var payouts = services.GetService<PayoutConfigs>() ?? throw new ReviewRefusedException("Signed payouts aren't configured here.");
                await payouts.UnlockChangesAsync(Guid.Parse(key), operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.Dmca:
                var dmca = services.GetRequiredService<Dmca.DmcaNotices>();
                var noticeId = Guid.Parse(key);
                await (action switch
                {
                    ReviewAction.Accept => dmca.UpholdAsync(noticeId, operatorId, reason, cancellationToken),
                    ReviewAction.Reject => dmca.RejectAsync(noticeId, operatorId, reason, cancellationToken),
                    ReviewAction.CourtAction => dmca.CourtActionAsync(noticeId, operatorId, reason, cancellationToken),
                    _ => dmca.WithdrawAsync(noticeId, operatorId, reason, cancellationToken),
                }).ConfigureAwait(false);
                break;
            case ReviewKind.TitleName:
                await DecideNameAsync(Guid.Parse(key), action == ReviewAction.Approve, operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            case ReviewKind.Drift:
            case ReviewKind.TitleSample:
                await RecordAsync(kind, key, action, operatorId, reason, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new ReviewRefusedException($"{kind} items are handled outside the console.");
        }

        LogResolved(logger, kind, key, action, operatorId);
    }

    /// <summary>Samples newly listed titles not yet considered (project.md §5). Returns how many were picked.</summary>
    public async Task<int> SampleTitlesAsync(int sampleBps, CancellationToken cancellationToken = default)
    {
        // Every title listed since the last pass is considered once: considered ones are ledger rows.
        var considered = db.LedgerEntries.Where(e => e.SubjectType == SubjectType && e.EntryType == "review.title-considered").Select(e => e.SubjectId);
        var fresh = await db.Titles.AsNoTracking()
            .Where(t => t.FirstListedAt != null && !considered.Contains(t.Id.ToString()))
            .Select(t => t.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var picked = 0;
        foreach (var titleId in fresh)
        {
            var sample = RandomNumberGenerator.GetInt32(10_000) < sampleBps;
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    var now = time.GetUtcNow();
                    if (sample)
                    {
                        db.Add(new TitleReviewSample { TitleId = titleId, SampledAt = now });
                    }

                    await ledger.AppendAsync(Entry("review.title-considered", titleId.ToString("D"), sample ? "sampled" : "passed", "system", null, now), ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
            picked += sample ? 1 : 0;
        }

        return picked;
    }

    private Task DecideNameAsync(Guid titleId, bool approve, string operatorId, string reason, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var title = await db.Titles.AsNoTracking().SingleAsync(t => t.Id == titleId, ct).ConfigureAwait(false);
                var type = approve ? Catalog.TitleCuration.Cleared : Catalog.TitleCuration.Rejected;
                await ledger.AppendAsync(Catalog.TitleCuration.Entry(title, type, Catalog.TitleCuration.Normalize(title.Name), operatorId, reason, $"review-{Guid.NewGuid():N}", time.GetUtcNow()), ct).ConfigureAwait(false);
            },
            cancellationToken);

    private async Task RecordAsync(ReviewKind kind, string key, ReviewAction action, string operatorId, string reason, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    var now = time.GetUtcNow();
                    db.Add(new ReviewAnswer { Kind = kind, Key = key, Action = action, OperatorId = operatorId, Reason = reason, At = now });
                    await ledger.AppendAsync(Entry($"review.{kind.ToString().ToLowerInvariant()}-resolved", $"{kind}:{key}", action.ToString(), operatorId, reason, now), ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new ReviewRefusedException("Another operator answered that item first.");
        }
    }

    private static LedgerEntry Entry(string type, string subject, string next, string actor, string? reason, DateTimeOffset now) => new()
    {
        OccurredAt = now,
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = subject,
        NextState = next,
        Source = "operator-console",
        Actor = actor,
        Reason = reason,
        CorrelationId = $"review-{Guid.NewGuid():N}",
        IdempotencyKey = $"{type}:{subject}",
    };

    private Task<List<OpenRow>> OpenLedgerItemsAsync(string subjectType, string opened, string closed, bool byState, CancellationToken cancellationToken) =>
        OpenLedgerItemsAsync(subjectType, opened, [closed], cancellationToken, byState);

    private async Task<List<OpenRow>> OpenLedgerItemsAsync(string subjectType, string opened, string[] closed, CancellationToken cancellationToken, bool byState = false)
    {
        // The latest open/close row per subject (and per reason, for pauses) decides; open ones are listed.
        var rows = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.SubjectType == subjectType && (e.EntryType == opened || closed.Contains(e.EntryType)))
            .OrderBy(e => e.Id)
            .Select(e => new OpenRow(e.SubjectId, e.EntryType, e.NextState, e.Reason, e.OccurredAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.GroupBy(r => byState ? $"{r.SubjectId}|{r.NextState}" : r.SubjectId).Select(g => g.Last()).Where(r => r.EntryType == opened)];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Review {Kind} {Key} answered {Action} by {OperatorId}.")]
    private static partial void LogResolved(ILogger logger, ReviewKind kind, string key, ReviewAction action, string operatorId);

    private sealed record OpenRow(string SubjectId, string EntryType, string? NextState, string? Reason, DateTimeOffset OccurredAt);
}

/// <summary>Samples newly listed titles every <see cref="OperatorOptions.SampleInterval"/>.</summary>
internal sealed partial class TitleSamplingService(IServiceScopeFactory scopes, IOptionsMonitor<OperatorOptions> options, TimeProvider time, ILogger<TitleSamplingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<OperatorReviews>().SampleTitlesAsync(options.CurrentValue.TitleSampleBps, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.SampleInterval, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Sampling titles for review failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public static class OperationsServiceCollectionExtensions
{
    /// <summary>The review queue and <c>Operators</c> settings; with <paramref name="worker"/>, title sampling.</summary>
    public static IServiceCollection AddFreesideReviewQueue(this IServiceCollection services, bool worker = false)
    {
        services.AddOptions<OperatorOptions>().BindConfiguration(OperatorOptions.SectionName)
            .Validate(o => o.TitleSampleBps is >= 0 and <= 10_000, "Operators:TitleSampleBps must be between 0 and 10000.")
            .Validate(o => o.SampleInterval > TimeSpan.Zero, "Operators:SampleInterval must be positive.")
            .ValidateOnStart();
        services.TryAddScoped<OperatorReviews>();
        services.TryAddScoped<DeveloperStanding>();
        services.TryAddScoped<Takedowns>();
        services.TryAddScoped<Messaging.QueueRetry>();
        if (worker)
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<Core.Messaging.IOutboxHandler, TakedownEmailHandler>());
            services.AddHostedService<TitleSamplingService>();
            services.AddHostedService<DeveloperStandingService>();
        }

        return services;
    }
}
