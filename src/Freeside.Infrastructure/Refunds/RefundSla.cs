using System.Globalization;
using System.Text.Json;
using Freeside.Core.Email;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
using Freeside.Core.Persistence;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Fees;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Refunds;

/// <summary>
/// The refund SLA (#119; project.md §4.7). An owed refund not sent within 7 days of the request
/// gives the developer a strike; the developer is warned 2 days before and told after. Three
/// strikes in a year pause new sales and put the developer in front of an operator. Buyers who
/// already own titles keep them (P3). Discretionary requests never cause strikes.
/// </summary>
public sealed partial class RefundSla(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOutbox outbox,
    SalesPauses pauses,
    TimeProvider time,
    ILogger<RefundSla> logger)
{
    public const string WarningMessageType = "developer.refund-sla-warning";
    public const string StrikeMessageType = "developer.refund-strike";
    public const string StrikeSubject = "developer-refund-strikes";
    public const string StrikeEntry = "refund.strike";
    public const int StrikesToPause = 3;

    public static readonly TimeSpan WarnBefore = TimeSpan.FromDays(2);
    public static readonly TimeSpan StrikeWindow = TimeSpan.FromDays(365);

    public sealed record SlaWarning(Guid DeveloperId, Guid RefundId, string TitleName, DateTimeOffset DueAt);

    public sealed record StrikeNotice(Guid DeveloperId, Guid RefundId, string TitleName, int Strikes, bool Paused);

    /// <summary>One pass: warnings, then strikes, then pauses.</summary>
    public async Task<(int Warned, int Struck)> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var warned = 0;
        var soon = now + WarnBefore;
        foreach (var id in await OpenOwedAsync(r => r.SlaWarnedAt == null && r.DueAt > now && r.DueAt <= soon, cancellationToken).ConfigureAwait(false))
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    var (request, title) = await LoadAsync(id, ct).ConfigureAwait(false);
                    if (request.AwaitsDeveloper && request.SlaWarnedAt is null)
                    {
                        request.MarkSlaWarned(now);
                        outbox.Add(WarningMessageType, JsonSerializer.Serialize(new SlaWarning(request.DeveloperId, request.Id, title, request.DueAt)), request.Id.ToString("N"));
                        warned++;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        var struck = 0;
        foreach (var id in await OpenOwedAsync(r => r.StruckAt == null && r.DueAt <= now, cancellationToken).ConfigureAwait(false))
        {
            Guid developerId = default;
            var strikes = 0;
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    var (request, title) = await LoadAsync(id, ct).ConfigureAwait(false);
                    if (!request.Strike(now))
                    {
                        return;
                    }

                    developerId = request.DeveloperId;
                    var since = now - StrikeWindow;
                    strikes = 1 + await db.RefundRequests.CountAsync(r => r.DeveloperId == developerId && r.Id != request.Id && r.StruckAt != null && r.StruckAt >= since, ct).ConfigureAwait(false);
                    await ledger.AppendAsync(new LedgerEntry
                    {
                        OccurredAt = now,
                        EntryType = StrikeEntry,
                        SubjectType = StrikeSubject,
                        SubjectId = developerId.ToString("D"),
                        NextState = strikes.ToString(CultureInfo.InvariantCulture),
                        Source = "system",
                        Actor = "system",
                        Reason = $"refund {request.Id:D} not sent by {request.DueAt:O}",
                        IdempotencyKey = $"refund:{request.Id:N}:strike",
                        CorrelationId = request.Id.ToString("N"),
                    }, ct).ConfigureAwait(false);
                    outbox.Add(StrikeMessageType, JsonSerializer.Serialize(new StrikeNotice(developerId, request.Id, title, strikes, strikes >= StrikesToPause)), request.Id.ToString("N"));
                },
                cancellationToken).ConfigureAwait(false);
            if (developerId == default)
            {
                continue;
            }

            struck++;
            LogStrike(developerId, id, strikes);
            if (strikes >= StrikesToPause)
            {
                // Pause and review (§4.7). SalesPauses writes the ledger row and the email; an operator ends it.
                await pauses.StartAsync(developerId, PauseReasons.RefundStrikes, $"{strikes} refunds weren't sent within {RefundRequest.Sla.Days} days in the last year", "system", id.ToString("N"), cancellationToken).ConfigureAwait(false);
                LogReview(developerId, strikes);
            }
        }

        return (warned, struck);
    }

    /// <summary>A developer's strikes in the last year.</summary>
    public Task<int> StrikesAsync(Guid developerId, CancellationToken cancellationToken = default)
    {
        var since = time.GetUtcNow() - StrikeWindow;
        return db.RefundRequests.CountAsync(r => r.DeveloperId == developerId && r.StruckAt != null && r.StruckAt >= since, cancellationToken);
    }

    private Task<List<Guid>> OpenOwedAsync(System.Linq.Expressions.Expression<Func<RefundRequest, bool>> filter, CancellationToken cancellationToken) =>
        db.RefundRequests.AsNoTracking()
            .Where(r => (r.Status == RefundStatus.Requested || r.Status == RefundStatus.Approved) && r.Eligibility != RefundEligibility.Discretionary)
            .Where(filter)
            .OrderBy(r => r.DueAt).Select(r => r.Id).Take(500)
            .ToListAsync(cancellationToken);

    private async Task<(RefundRequest Request, string Title)> LoadAsync(Guid id, CancellationToken ct)
    {
        var request = await db.RefundRequests.SingleAsync(r => r.Id == id, ct).ConfigureAwait(false);
        var title = await db.Titles.AsNoTracking().Where(t => t.Id == request.TitleId).Select(t => t.Name).SingleAsync(ct).ConfigureAwait(false);
        return (request, title);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Developer {DeveloperId} got a refund strike for {RefundId} ({Strikes} in the last year).")]
    private partial void LogStrike(Guid developerId, Guid refundId, int strikes);

    [LoggerMessage(Level = LogLevel.Error, Message = "Developer {DeveloperId} has {Strikes} refund strikes; sales paused. Needs an operator review.")]
    private partial void LogReview(Guid developerId, int strikes);
}

internal sealed class RefundSlaWarningEmailHandler(FreesideDbContext db, IEmailSender sender) : FeeNoticeEmailHandler<RefundSla.SlaWarning>(db, sender)
{
    public override string MessageType => RefundSla.WarningMessageType;

    protected override Guid DeveloperOf(RefundSla.SlaWarning notice) => notice.DeveloperId;

    protected override (string Subject, string Body) Compose(RefundSla.SlaWarning notice) => (
        $"Freeside: a refund for {notice.TitleName} is due {notice.DueAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
        $"""
        A buyer is owed a refund for {notice.TitleName}. Send it from your wallet and record it at /developer/refunds by {notice.DueAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC.

        If it isn't sent by then, it counts as a strike. Three strikes in a year pause new sales until Freeside reviews them.
        """);
}

internal sealed class RefundStrikeEmailHandler(FreesideDbContext db, IEmailSender sender) : FeeNoticeEmailHandler<RefundSla.StrikeNotice>(db, sender)
{
    public override string MessageType => RefundSla.StrikeMessageType;

    protected override Guid DeveloperOf(RefundSla.StrikeNotice notice) => notice.DeveloperId;

    protected override (string Subject, string Body) Compose(RefundSla.StrikeNotice notice) => (
        $"Freeside: refund strike {notice.Strikes} of {RefundSla.StrikesToPause}",
        $"""
        The refund for {notice.TitleName} wasn't sent within {RefundRequest.Sla.Days} days, so it counts as a strike. You have {notice.Strikes} in the last year.
        {(notice.Paused
            ? "That's the limit, so new sales are paused while Freeside reviews your refunds. Buyers who already own your titles keep them."
            : $"At {RefundSla.StrikesToPause}, new sales pause until Freeside reviews them.")}

        The buyer is still owed the refund. Send it and record it at /developer/refunds.
        """);
}
