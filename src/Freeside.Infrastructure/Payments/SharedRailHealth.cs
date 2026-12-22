using Freeside.Core.Ledger;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Payments;

/// <summary>A rail's breaker as every process sees it (#137). <c>opened_at</c> is null while closed.</summary>
internal sealed class RailBreakerRecord
{
    public string Rail { get; set; } = "";

    public DateTimeOffset? OpenedAt { get; set; }

    public int FailedTrials { get; set; }

    /// <summary>Goes up by one at each shared switch; a process's switch counts only if it saw the latest one.</summary>
    public long Generation { get; set; }

    public string? Reason { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A rail turned off for one developer until <see cref="Until"/> (#137).</summary>
internal sealed class RailRejectionRecord
{
    public string DeveloperId { get; set; } = "";

    public string Rail { get; set; } = "";

    public DateTimeOffset Until { get; set; }
}

internal sealed class RailBreakerRecordConfiguration : IEntityTypeConfiguration<RailBreakerRecord>
{
    public void Configure(EntityTypeBuilder<RailBreakerRecord> entity)
    {
        entity.ToTable("rail_breakers", t => t.HasCheckConstraint("ck_rail_breakers_counts", "failed_trials >= 0 AND generation >= 0"));
        entity.HasKey(r => r.Rail);
        entity.Property(r => r.Rail).HasMaxLength(LedgerEntry.MaxNameLength);
        entity.Property(r => r.Reason).HasMaxLength(LedgerEntry.MaxReasonLength);
    }
}

internal sealed class RailRejectionRecordConfiguration : IEntityTypeConfiguration<RailRejectionRecord>
{
    public void Configure(EntityTypeBuilder<RailRejectionRecord> entity)
    {
        entity.ToTable("rail_rejections");
        entity.HasKey(r => new { r.DeveloperId, r.Rail });
        entity.Property(r => r.DeveloperId).HasMaxLength(LedgerEntry.MaxIdLength);
        entity.Property(r => r.Rail).HasMaxLength(LedgerEntry.MaxNameLength);
    }
}

/// <summary>The outcome of offering one process's transition to the shared state.</summary>
internal sealed record SharedSwitch(BreakerTransition Transition, long Generation);

/// <summary>
/// The shared copy of <see cref="RailHealth"/> in Postgres (#137). A process's breaker transition
/// becomes a shared switch only if it changes what every process sees, and only if that process
/// had seen the latest switch (its generation matches): so a replica that opened a breaker a moment
/// after another doesn't record a second opening, and a stale replica can't close a breaker that
/// another just reopened. Each shared switch is one ledger row, keyed by rail and generation.
/// </summary>
internal sealed class SharedRailHealth(FreesideDbContext db, IUnitOfWork unitOfWork, ILedgerWriter ledger, TimeProvider time)
{
    public const string EntryType = "rail.breaker";
    public const string SubjectType = "rail";

    /// <summary>Applies the transition if it changes the shared state. Returns the switch, or null.</summary>
    public async Task<SharedSwitch?> OfferAsync(BreakerTransition transition, string process, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        SharedSwitch? result = null;
        await unitOfWork.ExecuteAsync(async ct =>
        {
            var rail = transition.Rail.Value;
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO rail_breakers (rail, failed_trials, generation, updated_at) VALUES ({rail}, 0, 0, {time.GetUtcNow()}) ON CONFLICT (rail) DO NOTHING",
                ct).ConfigureAwait(false);
            var row = await db.RailBreakers.FromSql($"SELECT * FROM rail_breakers WHERE rail = {rail} FOR UPDATE")
                .AsTracking().SingleAsync(ct).ConfigureAwait(false);

            var applies = transition.To == BreakerState.Open
                ? row.OpenedAt is null || (transition.From == BreakerState.HalfOpen && row.Generation == transition.Generation)
                : row.OpenedAt is not null && row.Generation == transition.Generation;
            if (!applies)
            {
                return;
            }

            var previous = row.OpenedAt is null ? BreakerState.Closed : transition.From;
            row.OpenedAt = transition.To == BreakerState.Open ? transition.OpenedAt ?? transition.At : null;
            row.FailedTrials = transition.To == BreakerState.Open ? transition.FailedTrials : 0;
            row.Generation++;
            row.Reason = Truncate(transition.Reason);
            row.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            await ledger.AppendAsync(
                new LedgerEntry
                {
                    OccurredAt = transition.At,
                    EntryType = EntryType,
                    SubjectType = SubjectType,
                    SubjectId = rail,
                    PreviousState = previous.ToString(),
                    NextState = transition.To.ToString(),
                    Source = "rail-health",
                    Actor = PaymentService.SystemActor,
                    Reason = Truncate($"{transition.Reason} (process {process})"),
                    CorrelationId = $"rail-health:{rail}",
                    IdempotencyKey = $"rail-breaker:{rail}:{row.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
                },
                ct).ConfigureAwait(false);
            result = new SharedSwitch(transition with { From = previous }, row.Generation);
        }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Records rejections; for each developer and rail, the later expiry wins.</summary>
    public async Task RejectAsync(IReadOnlyList<AccountRejection> rejections, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rejections);
        foreach (var rejection in rejections)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO rail_rejections (developer_id, rail, until) VALUES ({rejection.DeveloperId}, {rejection.Rail.Value}, {rejection.Until})
                ON CONFLICT (developer_id, rail) DO UPDATE SET until = GREATEST(rail_rejections.until, excluded.until)
                """, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies the shared breakers and live rejections into this process's <paramref name="health"/>.</summary>
    public async Task<IReadOnlyList<RailId>> AdoptAsync(RailHealth health, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(health);
        var breakers = await db.RailBreakers.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var rejections = await db.RailRejections.AsNoTracking().Where(r => r.Until > now).ToListAsync(cancellationToken).ConfigureAwait(false);

        var rails = new List<RailId>(breakers.Count);
        foreach (var breaker in breakers)
        {
            var rail = new RailId(breaker.Rail);
            health.Adopt(rail, new SharedBreaker(breaker.OpenedAt, breaker.FailedTrials, breaker.Generation));
            rails.Add(rail);
        }

        foreach (var rejection in rejections)
        {
            health.AdoptRejection(new AccountRejection(rejection.DeveloperId, new RailId(rejection.Rail), rejection.Until));
        }

        return rails;
    }

    private static string Truncate(string text) => text.Length <= LedgerEntry.MaxReasonLength ? text : text[..LedgerEntry.MaxReasonLength];
}
