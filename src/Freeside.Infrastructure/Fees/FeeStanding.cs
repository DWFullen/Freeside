using System.Text.Json;
using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Core.Messaging;
using Freeside.Core.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Fees;

/// <summary>The <c>Fees:Pool</c> section (project.md §4.4).</summary>
public sealed class FeePoolOptions
{
    public const string SectionName = "Fees:Pool";

    /// <summary>
    /// Fees a developer without a mandate may owe before new sales pause: $50 (D4). The only
    /// unsecured credit in the system (project.md §4.4, open-ended credit rejected).
    /// </summary>
    public long GraceMinor { get; set; } = 5_000;

    /// <summary>
    /// The pool balance alerts are measured against: alerts go out at 50%, 20% and 0% of it. $100,
    /// the size of one listing fee, until developers can set their own.
    /// </summary>
    public long TargetMinor { get; set; } = 10_000;
}

internal sealed class FeePoolOptionsValidator : IValidateOptions<FeePoolOptions>
{
    public ValidateOptionsResult Validate(string? name, FeePoolOptions options) =>
        options.GraceMinor < 0 || options.TargetMinor <= 0
            ? ValidateOptionsResult.Fail("Fees:Pool:GraceMinor must not be negative and Fees:Pool:TargetMinor must be more than 0.")
            : ValidateOptionsResult.Success;
}

/// <summary>A checkout whose fee doesn't fit in the developer's pool plus grace allowance.</summary>
public sealed class FeeAllowanceExceededException : Exception
{
    public FeeAllowanceExceededException()
    {
    }

    public FeeAllowanceExceededException(string message)
        : base(message)
    {
    }

    public FeeAllowanceExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>How low a developer's pool is, against <see cref="FeePoolOptions.TargetMinor"/>.</summary>
public enum PoolLevel
{
    /// <summary>Above half the target.</summary>
    Healthy = 0,

    /// <summary>At or below 50%.</summary>
    Half = 1,

    /// <summary>At or below 20%.</summary>
    Low = 2,

    /// <summary>Empty: sales now draw on the grace allowance.</summary>
    Empty = 3,
}

/// <summary>The last pool level a developer was alerted about, so each drop alerts once.</summary>
public sealed class PoolAlertState
{
    public PoolAlertState(Guid developerId, PoolLevel level, DateTimeOffset changedAt)
    {
        DeveloperId = developerId;
        Level = level;
        ChangedAt = changedAt;
    }

    public Guid DeveloperId { get; private set; }

    public PoolLevel Level { get; set; }

    public DateTimeOffset ChangedAt { get; set; }
}

/// <summary>
/// Fee reservations, the grace allowance, pool alerts and the grace pause (#112; project.md §4.4,
/// §4.5 step 1). Only developers without an active ACH mandate are held to their pool: a developer
/// with a mandate is never refused or paused for a low balance (P7), and nothing here reacts to a
/// platform-side failure (P8). Pauses stop new sales only (P3).
/// </summary>
public sealed partial class FeeStanding(
    FreesideDbContext db,
    FeeAccounts accounts,
    SalesPauses pauses,
    IOutbox outbox,
    Core.Persistence.IUnitOfWork unitOfWork,
    IOptionsMonitor<FeePoolOptions> options,
    TimeProvider time,
    ILogger<FeeStanding> logger)
{
    public const string ReviewMessageType = "fee.standing-review";
    public const string PoolLowMessageType = "fee.pool-low";

    /// <summary>Whether the developer has an active mandate, so checkout doesn't hold their fees (P7).</summary>
    public Task<bool> HasMandateAsync(Guid developerId, CancellationToken cancellationToken = default) =>
        db.FeeMandates.AsNoTracking().AnyAsync(m => m.DeveloperId == developerId && m.Status == MandateStatus.Active, cancellationToken);

    /// <summary>
    /// Run inside the transaction that writes a checkout's fee hold: serializes checkouts for one
    /// developer, so simultaneous ones can't overdraw pool plus grace, and refuses a fee that doesn't fit.
    /// </summary>
    /// <exception cref="FeeAllowanceExceededException">The fee doesn't fit.</exception>
    public async Task RequireRoomAsync(Guid developerId, long feeMinor, CancellationToken cancellationToken)
    {
        var key = "fee-account:" + developerId.ToString("D");
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken).ConfigureAwait(false);
        var account = await accounts.GetAsync(developerId, cancellationToken).ConfigureAwait(false);
        var available = account.AvailableMinor(options.CurrentValue.GraceMinor);
        if (feeMinor > available)
        {
            LogNoRoom(logger, developerId, feeMinor, available);
            throw new FeeAllowanceExceededException($"The fee of {feeMinor} cents doesn't fit in the {available} cents left of pool plus grace.");
        }
    }

    /// <summary>Asks the worker to review a developer's standing after this unit of work commits.</summary>
    public void RequestReview(Guid developerId, string correlationId) =>
        outbox.Add(ReviewMessageType, JsonSerializer.Serialize(new ReviewRequested(developerId)), correlationId);

    /// <summary>
    /// Brings one developer's grace pause and pool alert up to date. Idempotent: run it as often as
    /// anything changes.
    /// </summary>
    public async Task ReviewAsync(Guid developerId, string correlationId, CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue;
        var hasMandate = await HasMandateAsync(developerId, cancellationToken).ConfigureAwait(false);
        var account = await accounts.GetAsync(developerId, cancellationToken).ConfigureAwait(false);

        // Settled fees only: a hold that expires shouldn't pause and then resume a developer.
        var pastGrace = !hasMandate && account.BalanceMinor + settings.GraceMinor <= 0;
        if (pastGrace)
        {
            await pauses.StartAsync(developerId, PauseReasons.GraceExceeded,
                $"owes {account.OwedMinor} cents with no ACH mandate; grace allowance is {settings.GraceMinor}", "system", correlationId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await pauses.EndAsync(developerId, PauseReasons.GraceExceeded,
                hasMandate ? "an ACH mandate is linked" : "the pool was topped up", "system", correlationId, cancellationToken).ConfigureAwait(false);
        }

        await AlertAsync(developerId, hasMandate, account, settings, correlationId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reviews every developer that isn't closed: the worker's backstop for missed messages.</summary>
    public async Task ReviewAllAsync(CancellationToken cancellationToken = default)
    {
        var ids = await db.Developers.AsNoTracking()
            .Where(d => d.Status != DeveloperStatus.Closed)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in ids)
        {
            await ReviewAsync(id, "fee-standing-sweep", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The level of a pool balance against a target.</summary>
    public static PoolLevel LevelOf(long balanceMinor, long targetMinor) =>
        balanceMinor <= 0 ? PoolLevel.Empty
        : balanceMinor * 5 <= targetMinor ? PoolLevel.Low
        : balanceMinor * 2 <= targetMinor ? PoolLevel.Half
        : PoolLevel.Healthy;

    private async Task AlertAsync(Guid developerId, bool hasMandate, FeeAccount account, FeePoolOptions settings, string correlationId, CancellationToken cancellationToken)
    {
        // A developer with a mandate can leave the pool at zero (§4.4): no alerts.
        var level = hasMandate ? PoolLevel.Healthy : LevelOf(account.BalanceMinor - account.HeldMinor, settings.TargetMinor);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var state = await db.PoolAlertStates.SingleOrDefaultAsync(s => s.DeveloperId == developerId, ct).ConfigureAwait(false);
                var last = state?.Level ?? PoolLevel.Healthy;
                if (level == last)
                {
                    return;
                }

                var now = time.GetUtcNow();
                if (state is null)
                {
                    db.PoolAlertStates.Add(new PoolAlertState(developerId, level, now));
                }
                else
                {
                    state.Level = level;
                    state.ChangedAt = now;
                }

                if (level > last)
                {
                    var balance = account.BalanceMinor - account.HeldMinor;
                    var topUp = Math.Max(settings.TargetMinor - balance, 100);
                    outbox.Add(PoolLowMessageType, JsonSerializer.Serialize(new PoolLow(developerId, level, balance, settings.TargetMinor, settings.GraceMinor, topUp)), correlationId);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    public sealed record ReviewRequested(Guid DeveloperId);

    /// <param name="BalanceMinor">The pool less fees held by open checkouts; negative while drawing on grace.</param>
    /// <param name="TopUpMinor">What brings the pool back to the target.</param>
    public sealed record PoolLow(Guid DeveloperId, PoolLevel Level, long BalanceMinor, long TargetMinor, long GraceMinor, long TopUpMinor);

    [LoggerMessage(Level = LogLevel.Information, Message = "Checkout for developer {DeveloperId} refused: fee {FeeMinor} cents, {AvailableMinor} cents of pool plus grace left.")]
    private static partial void LogNoRoom(ILogger logger, Guid developerId, long feeMinor, long availableMinor);
}

/// <summary>Reviews a developer's standing when the worker picks up a <see cref="FeeStanding.ReviewMessageType"/> message.</summary>
internal sealed class FeeStandingReviewHandler(FeeStanding standing) : IOutboxHandler
{
    public string MessageType => FeeStanding.ReviewMessageType;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var request = JsonSerializer.Deserialize<FeeStanding.ReviewRequested>(message.Payload) ?? throw new InvalidOperationException("Empty review message.");
        await standing.ReviewAsync(request.DeveloperId, message.CorrelationId ?? "fee-standing", cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// After a payment changes a fee account (a sale's fee accrues or its hold is released, or a
/// listing fee or top-up is credited), asks for a review of that developer's standing. Runs in the
/// payment's transaction; the review itself runs after it commits.
/// </summary>
internal sealed class FeeStandingObserver(FreesideDbContext db, FeeStanding standing) : IPaymentObserver
{
    public async Task OnPaymentChangedAsync(PaymentChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        Guid? developerId = null;
        if (Guid.TryParseExact(change.OrderRef, "N", out var orderId))
        {
            developerId = await db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => (Guid?)o.DeveloperId).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (PlatformPayment.TryParseRef(change.OrderRef, out var paymentId))
        {
            developerId = await db.PlatformPayments.AsNoTracking().Where(p => p.Id == paymentId).Select(p => (Guid?)p.DeveloperId).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        if (developerId is { } id)
        {
            standing.RequestReview(id, $"payment-{change.InvoiceKey}");
        }
    }
}

internal sealed class PoolAlertStateConfiguration : Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<PoolAlertState>
{
    public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PoolAlertState> entity)
    {
        entity.ToTable("pool_alert_states", t => t.HasCheckConstraint("ck_pool_alert_states_level", "level IN ('Healthy', 'Half', 'Low', 'Empty')"));
        entity.HasKey(s => s.DeveloperId);
        entity.Property(s => s.Level).HasConversion<string>().HasMaxLength(16);
        entity.HasOne<Developer>().WithMany().HasForeignKey(s => s.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}
