using Freeside.Core.Ledger;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Messaging;

/// <summary>A queue row that ran out of attempts, as the operator console shows it. No payload: it may hold personal data.</summary>
public sealed record DeadRow(string Queue, long Id, string Type, string? Error, int Attempts, DateTimeOffset? DeadAt, string? CorrelationId);

/// <summary>A retry the operator can't make. The message is safe to show them.</summary>
public sealed class QueueRetryRefusedException(string message) : Exception(message);

/// <summary>
/// Operator retry of Dead queue rows (#248). A retry puts the row back to Pending with its
/// attempts reset, so it goes through the normal claim (<c>FOR UPDATE SKIP LOCKED</c> plus the
/// lease) and no handler ever runs twice at once. The status check and the ledger row are in one
/// transaction, so a row is retried once per operator answer. Handlers are idempotent already
/// (AGENTS.md §4.6), which is what makes a second delivery safe.
/// </summary>
public sealed partial class QueueRetry(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, TimeProvider time, ILogger<QueueRetry> logger)
{
    public const string EntryType = "queue.retried";
    public const int MaxListed = 100;

    /// <summary>Retention clears a Dead row's payload after this long (#135), so it can't be retried.</summary>
    public static readonly TimeSpan RetryWindow = TimeSpan.FromDays(90);

    private const int _maxErrorShown = 300;

    public static IReadOnlyList<string> Queues { get; } = [QueueDefinition.Jobs.Name, QueueDefinition.Inbox.Name, QueueDefinition.Outbox.Name];

    /// <summary>Dead rows still in the retry window, newest first, at most <see cref="MaxListed"/> per queue.</summary>
    public async Task<IReadOnlyList<DeadRow>> DeadAsync(CancellationToken cancellationToken = default)
    {
        var since = time.GetUtcNow() - RetryWindow;
        var jobs = await Dead(db.Set<JobRecord>(), since).Select(r => new Raw(r.Id, r.JobType, r.LastError, r.Attempts, r.CompletedAt, r.CorrelationId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var inbox = await Dead(db.Set<InboxRecord>(), since).Select(r => new Raw(r.Id, r.Source + "/" + r.MessageType, r.LastError, r.Attempts, r.CompletedAt, r.CorrelationId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var outbox = await Dead(db.Set<OutboxRecord>(), since).Select(r => new Raw(r.Id, r.MessageType, r.LastError, r.Attempts, r.CompletedAt, r.CorrelationId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        IEnumerable<DeadRow> Rows(string queue, List<Raw> raw) => raw.Select(r => new DeadRow(
            queue, r.Id, r.Type, r.Error is { Length: > _maxErrorShown } e ? e[.._maxErrorShown] + "…" : r.Error, r.Attempts, r.DeadAt, r.CorrelationId));
        var rows = Rows(QueueDefinition.Jobs.Name, jobs).Concat(Rows(QueueDefinition.Inbox.Name, inbox)).Concat(Rows(QueueDefinition.Outbox.Name, outbox));
        return [.. rows.OrderByDescending(r => r.DeadAt)];
    }

    /// <summary>Sends one Dead row through again. The operator's identity and reason go to the ledger.</summary>
    public async Task RetryAsync(string queue, long id, string operatorId, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorId);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new QueueRetryRefusedException("Give a reason. It goes on the ledger with your name.");
        }

        reason = reason.Trim();
        if (reason.Length > LedgerEntry.MaxReasonLength)
        {
            reason = reason[..LedgerEntry.MaxReasonLength];
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var now = time.GetUtcNow();
                var since = now - RetryWindow;
                var reset = queue switch
                {
                    _ when queue == QueueDefinition.Jobs.Name => await ResetAsync(db.Set<JobRecord>(), id, since, now, ct).ConfigureAwait(false),
                    _ when queue == QueueDefinition.Inbox.Name => await ResetAsync(db.Set<InboxRecord>(), id, since, now, ct).ConfigureAwait(false),
                    _ when queue == QueueDefinition.Outbox.Name => await ResetAsync(db.Set<OutboxRecord>(), id, since, now, ct).ConfigureAwait(false),
                    _ => throw new QueueRetryRefusedException("No such queue."),
                };
                if (reset != 1)
                {
                    throw new QueueRetryRefusedException("That row isn't Dead any more, or it's past the 90 days its payload is kept.");
                }

                await ledger.AppendAsync(new LedgerEntry
                {
                    OccurredAt = now,
                    EntryType = EntryType,
                    SubjectType = "queue-row",
                    SubjectId = $"{queue}:{id}",
                    PreviousState = "Dead",
                    NextState = "Pending",
                    Source = "operator-console",
                    Actor = operatorId,
                    Reason = reason,
                    CorrelationId = $"retry-{Guid.NewGuid():N}",
                }, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        LogRetried(logger, queue, id, operatorId);
    }

    private static IQueryable<T> Dead<T>(IQueryable<T> set, DateTimeOffset since)
        where T : QueueRecord =>
        set.AsNoTracking().Where(r => r.Status == WorkStatus.Dead && r.CompletedAt > since).OrderByDescending(r => r.CompletedAt).Take(MaxListed);

    private static Task<int> ResetAsync<T>(IQueryable<T> set, long id, DateTimeOffset since, DateTimeOffset now, CancellationToken ct)
        where T : QueueRecord =>
        set.Where(r => r.Id == id && r.Status == WorkStatus.Dead && r.CompletedAt > since)
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, WorkStatus.Pending)
                    .SetProperty(r => r.Attempts, 0)
                    .SetProperty(r => r.RunAfter, now)
                    .SetProperty(r => r.CompletedAt, (DateTimeOffset?)null)
                    .SetProperty(r => r.LockedBy, (string?)null)
                    .SetProperty(r => r.LockedUntil, (DateTimeOffset?)null),
                ct);

    private sealed record Raw(long Id, string Type, string? Error, int Attempts, DateTimeOffset? DeadAt, string? CorrelationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dead {Queue} row {Id} sent back to Pending by {OperatorId}.")]
    private static partial void LogRetried(ILogger logger, string queue, long id, string operatorId);
}
