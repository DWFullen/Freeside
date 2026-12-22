using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
using Freeside.Core.Monetary;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Fees;

/// <summary>The <c>Fees:Debits</c> section (project.md §4.4, D4).</summary>
public sealed class FeeDebitOptions
{
    public const string SectionName = "Fees:Debits";

    /// <summary>Owed fees that trigger a debit at once: $500.</summary>
    public long ThresholdMinor { get; set; } = 50_000;

    /// <summary>Debits under $10 roll forward to the next cycle.</summary>
    public long MinimumMinor { get; set; } = 1_000;

    /// <summary>Each debit is announced this many US banking days ahead.</summary>
    public int NoticeBankingDays { get; set; } = 2;

    /// <summary>How long an insufficient-funds return has to be fixed before sales pause.</summary>
    public TimeSpan FixWithin { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a settled debit is still checked for a late return (60-day R10/R11, plus margin).</summary>
    public TimeSpan WatchSettledFor { get; set; } = TimeSpan.FromDays(75);

    public TimeSpan RunEvery { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>A mandate that can't be linked. The message is safe to show the developer.</summary>
public sealed class MandateRefusedException : Exception
{
    public MandateRefusedException()
    {
    }

    public MandateRefusedException(string message)
        : base(message)
    {
    }

    public MandateRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// ACH mandates and the debits that collect accrued fees (#113; project.md §4.4, D4). Every debit
/// is announced 2 banking days ahead, collects at most what is still owed, and every attempt,
/// settlement and return is a ledger row. Returns are handled by their Nacha code.
/// </summary>
public sealed partial class FeeDebits(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOutbox outbox,
    FeeAccounts accounts,
    SalesPauses pauses,
    IServiceProvider services,
    IOptionsMonitor<FeeDebitOptions> options,
    TimeProvider time,
    ILogger<FeeDebits> logger)
{
    public const string SubjectType = "fee-debit";
    public const string MandateSubjectType = "fee-mandate";
    public const string AnnouncedMessageType = "fee.debit-announced";
    public const string ReturnedMessageType = "fee.debit-returned";

    /// <summary>R01 insufficient funds, R09 uncollected funds: re-present (at most twice) and allow 7 days to fix.</summary>
    public static readonly IReadOnlySet<string> InsufficientFunds = new HashSet<string>(StringComparer.Ordinal) { "R01", "R09" };

    /// <summary>R02 account closed, R03 no account, R04 invalid number: the mandate is dead.</summary>
    public static readonly IReadOnlySet<string> AccountGone = new HashSet<string>(StringComparer.Ordinal) { "R02", "R03", "R04" };

    /// <summary>R10, R11 (consumer) and R29 (corporate) unauthorized: pause at once and review.</summary>
    public static readonly IReadOnlySet<string> Unauthorized = new HashSet<string>(StringComparer.Ordinal) { "R10", "R11", "R29" };

    /// <summary>Records a linked account's authorization. Replaces the active mandate, if any.</summary>
    public async Task<FeeMandate> LinkAsync(Guid developerId, string providerRef, DebitClass debitClass, Guid authorizedBy, string authorizationVersion, string authorizationText, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationText);
        if (string.IsNullOrWhiteSpace(providerRef) || providerRef.Length > FeeMandate.MaxProviderRefLength || System.Text.RegularExpressions.Regex.IsMatch(providerRef, "[0-9]{9,}"))
        {
            throw new MandateRefusedException("Link the account through the bank-linking step; account and routing numbers are never stored here.");
        }

        if (string.IsNullOrWhiteSpace(authorizationVersion) || authorizationVersion.Length > FeeMandate.MaxVersionLength)
        {
            throw new MandateRefusedException("The authorization version is missing.");
        }

        var now = time.GetUtcNow();
        var mandate = new FeeMandate(Guid.NewGuid(), developerId, providerRef, debitClass, authorizedBy, authorizationVersion,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(authorizationText))), now);
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                foreach (var old in await db.FeeMandates.Where(m => m.DeveloperId == developerId && m.Status == MandateStatus.Active).ToListAsync(ct).ConfigureAwait(false))
                {
                    old.End(MandateStatus.Revoked, "replaced by a new link", now);
                    await ledger.AppendAsync(MandateEntry(old, "fee-mandate.ended", "replaced", correlationId), ct).ConfigureAwait(false);
                }

                // Save the old one's end first: only one mandate is active at a time.
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                db.FeeMandates.Add(mandate);
                await ledger.AppendAsync(MandateEntry(mandate, "fee-mandate.linked", $"{debitClass}, authorization {authorizationVersion}", correlationId), ct).ConfigureAwait(false);

                // A grace pause ends as soon as a mandate exists (P7).
                outbox.Add(FeeStanding.ReviewMessageType, JsonSerializer.Serialize(new FeeStanding.ReviewRequested(developerId)), correlationId);
            },
            cancellationToken).ConfigureAwait(false);
        return mandate;
    }

    public Task<FeeMandate?> ActiveMandateAsync(Guid developerId, CancellationToken cancellationToken = default) =>
        db.FeeMandates.AsNoTracking().SingleOrDefaultAsync(m => m.DeveloperId == developerId && m.Status == MandateStatus.Active, cancellationToken);

    /// <summary>One pass: announce what is due, start what was announced, and follow what was started.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await FollowAsync(cancellationToken).ConfigureAwait(false);
        await InitiateAsync(cancellationToken).ConfigureAwait(false);
        await AnnounceAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task AnnounceAsync(CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var mandates = await db.FeeMandates.AsNoTracking().Where(m => m.Status == MandateStatus.Active).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var mandate in mandates)
        {
            var developerId = mandate.DeveloperId;
            if (await db.FeeDebits.AnyAsync(d => d.DeveloperId == developerId && (d.State == FeeDebitState.Announced || d.State == FeeDebitState.Initiated), cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var account = await accounts.GetAsync(developerId, cancellationToken).ConfigureAwait(false);
            var due = account.CollectableMinor;
            var cycleDone = await db.FeeDebits.AnyAsync(d => d.DeveloperId == developerId && d.Attempt == 1 && d.AnnouncedAt >= monthStart && d.State != FeeDebitState.Cancelled, cancellationToken).ConfigureAwait(false);
            if (!(due >= settings.ThresholdMinor || (due >= settings.MinimumMinor && !cycleDone)))
            {
                continue;
            }

            var debit = new FeeDebit(Guid.NewGuid(), developerId, mandate.Id, due, 1, null, BankingDays.Add(today, settings.NoticeBankingDays), $"fee-debit-{Guid.NewGuid():N}", now);
            await SaveAnnouncedAsync(debit, due >= settings.ThresholdMinor ? "accrued fees reached the threshold" : "monthly collection", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SaveAnnouncedAsync(FeeDebit debit, string why, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    db.FeeDebits.Add(debit);
                    await ledger.AppendAsync(DebitEntry(debit, "fee-debit.announced", null, $"{why}; attempt {debit.Attempt}; debit on {debit.DebitOn:yyyy-MM-dd}"), ct).ConfigureAwait(false);
                    outbox.Add(AnnouncedMessageType, JsonSerializer.Serialize(new DebitAnnounced(debit.DeveloperId, debit.AmountMinor, debit.DebitOn, debit.Attempt)), debit.CorrelationId);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Another worker announced one for this developer first.
            db.ChangeTracker.Clear();
        }
    }

    private async Task InitiateAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (!BankingDays.IsBankingDay(today))
        {
            return;
        }

        var collector = services.GetService<IFeeCollector>();
        var due = await db.FeeDebits.Where(d => d.State == FeeDebitState.Announced && d.DebitOn <= today).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var debit in due)
        {
            var mandate = await db.FeeMandates.AsNoTracking().SingleAsync(m => m.Id == debit.MandateId, cancellationToken).ConfigureAwait(false);
            var account = await accounts.GetAsync(debit.DeveloperId, cancellationToken).ConfigureAwait(false);

            // Never more than announced, and never more than is still owed (fees paid meanwhile).
            var amount = Math.Min(debit.AmountMinor, account.CollectableMinor);
            if (!mandate.IsActive || amount <= 0)
            {
                await CancelAsync(debit, mandate.IsActive ? "nothing owed any more" : "the mandate ended", cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (collector is null)
            {
                // P8: losing the ACH provider never pauses anyone; fees keep accruing.
                LogNoCollector(logger);
                return;
            }

            DebitId providerId;
            try
            {
                providerId = await collector.InitiateDebitAsync(
                    new DebitRequest(debit.DeveloperId.ToString("D"), mandate.ProviderRef, new Money(amount, Currency.Usd), $"fee-debit:{debit.Id}"),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
            {
                // The provider is down: try again next pass. The same idempotency key makes a retry safe.
                LogProviderFailed(logger, debit.Id, ex);
                continue;
            }

            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    debit.Initiate(providerId.Value, amount, time.GetUtcNow());
                    await ledger.AppendAsync(DebitEntry(debit, "fee-debit.initiated", FeeDebitState.Announced, $"provider debit {providerId}"), ct).ConfigureAwait(false);
                    await ledger.AppendAsync(accounts.Entry(debit.DeveloperId, FeeEntries.DebitInitiated, new Money(amount, Currency.Usd), $"fee:debit:{debit.Id}:initiated",
                        "ach", providerId.Value, $"attempt {debit.Attempt}", debit.CorrelationId), ct).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task FollowAsync(CancellationToken cancellationToken)
    {
        var collector = services.GetService<IFeeCollector>();
        if (collector is null)
        {
            return;
        }

        var settings = options.CurrentValue;
        var since = time.GetUtcNow() - settings.WatchSettledFor;
        var open = await db.FeeDebits
            .Where(d => d.State == FeeDebitState.Initiated || (d.State == FeeDebitState.Settled && d.InitiatedAt >= since))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var debit in open)
        {
            DebitStatus status;
            try
            {
                status = await collector.GetDebitAsync(new DebitId(debit.ProviderDebitId!), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
            {
                LogProviderFailed(logger, debit.Id, ex);
                continue;
            }

            if (status.State == DebitState.Settled && debit.State == FeeDebitState.Initiated)
            {
                await unitOfWork.ExecuteAsync(
                    async ct =>
                    {
                        debit.Settle(time.GetUtcNow());
                        await ledger.AppendAsync(DebitEntry(debit, "fee-debit.settled", FeeDebitState.Initiated, null), ct).ConfigureAwait(false);
                        await ledger.AppendAsync(accounts.Entry(debit.DeveloperId, FeeEntries.DebitSettled, new Money(debit.InitiatedMinor!.Value, Currency.Usd),
                            $"fee:debit:{debit.Id}:settled", "ach", debit.ProviderDebitId, null, debit.CorrelationId), ct).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
                await ResolveReturnsAsync(debit.DeveloperId, cancellationToken).ConfigureAwait(false);
            }
            else if (status.State == DebitState.Returned)
            {
                await ReturnedAsync(debit, status.ReturnCode ?? "R??", cancellationToken).ConfigureAwait(false);
            }
        }

        await PauseUnfixedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReturnedAsync(FeeDebit debit, string code, CancellationToken cancellationToken)
    {
        var before = debit.State;
        var settings = options.CurrentValue;
        var now = time.GetUtcNow();
        var mandate = await db.FeeMandates.SingleAsync(m => m.Id == debit.MandateId, cancellationToken).ConfigureAwait(false);
        string handling;
        FeeDebit? next = null;
        if (InsufficientFunds.Contains(code))
        {
            handling = debit.Attempt < 3 ? $"re-presented (attempt {debit.Attempt + 1}); fix within {settings.FixWithin.Days} days" : $"no re-presentments left; fix within {settings.FixWithin.Days} days";
            if (debit.Attempt < 3 && mandate.IsActive)
            {
                next = new FeeDebit(Guid.NewGuid(), debit.DeveloperId, mandate.Id, debit.InitiatedMinor!.Value, debit.Attempt + 1, debit.FirstDebitId ?? debit.Id,
                    BankingDays.Add(DateOnly.FromDateTime(now.UtcDateTime), settings.NoticeBankingDays), debit.CorrelationId, now);
            }
        }
        else if (AccountGone.Contains(code))
        {
            mandate.End(MandateStatus.Invalid, $"bank return {code}", now);
            handling = "the linked account can't be debited; link it again";
        }
        else if (Unauthorized.Contains(code))
        {
            mandate.End(MandateStatus.Revoked, $"unauthorized-debit return {code}", now);
            handling = "unauthorized-debit return: sales paused and sent to review";
        }
        else
        {
            handling = "unrecognized return code: sent to review; sales continue (only the §4.4 triggers pause)";
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                debit.Return(code, now);
                await ledger.AppendAsync(DebitEntry(debit, "fee-debit.returned", before, $"{code}: {handling}"), ct).ConfigureAwait(false);
                await ledger.AppendAsync(accounts.Entry(debit.DeveloperId, FeeEntries.DebitReturned, new Money(debit.InitiatedMinor!.Value, Currency.Usd),
                    $"fee:debit:{debit.Id}:returned", "ach", debit.ProviderDebitId, code, debit.CorrelationId), ct).ConfigureAwait(false);
                if (mandate.Status != MandateStatus.Active)
                {
                    await ledger.AppendAsync(MandateEntry(mandate, "fee-mandate.ended", $"{mandate.Status}: {mandate.EndReason}", debit.CorrelationId), ct).ConfigureAwait(false);
                }

                if (InsufficientFunds.Contains(code))
                {
                    await ledger.AppendAsync(DebitEntry(debit, ToFix, debit.State, $"fix by {(now + settings.FixWithin):O}"), ct).ConfigureAwait(false);
                }

                if (next is not null)
                {
                    db.FeeDebits.Add(next);
                    await ledger.AppendAsync(DebitEntry(next, "fee-debit.announced", null, $"re-presentment after {code}; attempt {next.Attempt}; debit on {next.DebitOn:yyyy-MM-dd}"), ct).ConfigureAwait(false);
                    outbox.Add(AnnouncedMessageType, JsonSerializer.Serialize(new DebitAnnounced(next.DeveloperId, next.AmountMinor, next.DebitOn, next.Attempt)), next.CorrelationId);
                }

                outbox.Add(ReturnedMessageType, JsonSerializer.Serialize(new DebitReturned(debit.DeveloperId, debit.InitiatedMinor!.Value, code, handling)), debit.CorrelationId);
            },
            cancellationToken).ConfigureAwait(false);
        LogReturned(logger, debit.Id, debit.DeveloperId, code, handling);

        if (Unauthorized.Contains(code))
        {
            await pauses.StartAsync(debit.DeveloperId, PauseReasons.UnauthorizedReturn, $"debit {debit.Id} returned {code}; review before resuming", "system", debit.CorrelationId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The entry type marking an insufficient-funds return the developer must fix.</summary>
    public const string ToFix = "fee-debit.return-to-fix";

    /// <summary>A return is fixed once nothing is owed beyond debits in flight, or a later debit settled.</summary>
    private async Task ResolveReturnsAsync(Guid developerId, CancellationToken cancellationToken)
    {
        var account = await accounts.GetAsync(developerId, cancellationToken).ConfigureAwait(false);
        if (account.OwedMinor - account.InFlightMinor <= 0)
        {
            await pauses.EndAsync(developerId, PauseReasons.ReturnNotFixed, "the returned fees were paid", "system", $"fee-fixed-{Guid.NewGuid():N}", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Pauses developers whose insufficient-funds return is still unpaid after the fix window.</summary>
    private async Task PauseUnfixedAsync(CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        var cutoff = time.GetUtcNow() - settings.FixWithin;
        var returned = await db.FeeDebits.AsNoTracking()
            .Where(d => d.State == FeeDebitState.Returned && (d.ReturnCode == "R01" || d.ReturnCode == "R09"))
            .GroupBy(d => d.DeveloperId)
            .Select(g => new { DeveloperId = g.Key, Latest = g.Max(d => d.UpdatedAt) })
            .Where(g => g.Latest <= cutoff)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var group in returned)
        {
            // The window runs from the latest return, so a re-presentment that is returned again restarts it.
            var developerId = group.DeveloperId;
            var latest = group.Latest;

            // Fixed: a debit after the return settled, or the fees were paid another way.
            var settledSince = await db.FeeDebits.AnyAsync(d => d.DeveloperId == developerId && d.State == FeeDebitState.Settled && d.UpdatedAt > latest, cancellationToken).ConfigureAwait(false);
            var account = await accounts.GetAsync(developerId, cancellationToken).ConfigureAwait(false);
            if (settledSince || account.OwedMinor - account.InFlightMinor <= 0)
            {
                continue;
            }

            await pauses.StartAsync(developerId, PauseReasons.ReturnNotFixed, $"insufficient-funds return not fixed within {settings.FixWithin.Days} days", "system", $"fee-unfixed-{Guid.NewGuid():N}", cancellationToken).ConfigureAwait(false);
        }
    }

    private Task CancelAsync(FeeDebit debit, string reason, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                debit.Cancel(time.GetUtcNow());
                await ledger.AppendAsync(DebitEntry(debit, "fee-debit.cancelled", FeeDebitState.Announced, reason), ct).ConfigureAwait(false);
            },
            cancellationToken);

    private LedgerEntry DebitEntry(FeeDebit debit, string type, FeeDebitState? previous, string? reason) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = type,
        SubjectType = SubjectType,
        SubjectId = debit.Id.ToString("D"),
        PreviousState = previous?.ToString(),
        NextState = debit.State.ToString(),
        FiatAmount = new Money(debit.InitiatedMinor ?? debit.AmountMinor, Currency.Usd),
        Source = "ach",
        SourceEventId = debit.ProviderDebitId,
        Actor = "system",
        Reason = reason,
        CorrelationId = debit.CorrelationId,
        IdempotencyKey = $"fee-debit:{debit.Id}:{type}",
    };

    private LedgerEntry MandateEntry(FeeMandate mandate, string type, string reason, string correlationId) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = type,
        SubjectType = MandateSubjectType,
        SubjectId = mandate.Id.ToString("D"),
        NextState = mandate.Status.ToString(),
        Source = "fees",
        Actor = "system",
        Reason = $"developer {mandate.DeveloperId}: {reason}",
        CorrelationId = correlationId,
    };

    public sealed record DebitAnnounced(Guid DeveloperId, long AmountMinor, DateOnly DebitOn, int Attempt);

    public sealed record DebitReturned(Guid DeveloperId, long AmountMinor, string Code, string Handling);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No ACH fee collector is configured: fees keep accruing and no one is paused (project.md P8).")]
    private static partial void LogNoCollector(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The ACH provider failed for debit {DebitId}; retrying next pass.")]
    private static partial void LogProviderFailed(ILogger logger, Guid debitId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fee debit {DebitId} for developer {DeveloperId} was returned {Code}: {Handling}.")]
    private static partial void LogReturned(ILogger logger, Guid debitId, Guid developerId, string code, string handling);
}

/// <summary>Runs <see cref="FeeDebits"/> on the worker every <c>Fees:Debits:RunEvery</c>.</summary>
internal sealed partial class FeeDebitScheduler(IServiceScopeFactory scopes, IOptionsMonitor<FeeDebitOptions> options, TimeProvider time, ILogger<FeeDebitScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<FeeDebits>().RunOnceAsync(stoppingToken).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<FeeStanding>().ReviewAllAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(options.CurrentValue.RunEvery, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The fee debit pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
