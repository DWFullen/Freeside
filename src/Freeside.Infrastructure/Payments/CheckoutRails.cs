using System.Text.Json;
using Freeside.Core.Ledger;
using Freeside.Core.Messaging;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments;

/// <summary>The payment requests one checkout got: at most one per layer, at least one in all.</summary>
public sealed record CheckoutInvoices(RailInvoice? OnChain, RailInvoice? Lightning);

/// <summary>No rail could take the payment: checkout fails cleanly, with no order left stuck (AGENTS.md §7.2).</summary>
public sealed class NoHealthyRailException : Exception
{
    public NoHealthyRailException()
        : base("None of the developer's payout rails can take a payment right now.")
    {
    }

    public NoHealthyRailException(string message)
        : base(message)
    {
    }

    public NoHealthyRailException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Creates a checkout's payment requests with failover (#95; project.md §4.2, P8; payments.md §8).
/// For each layer it tries the developer's rails in their order and takes the first that answers:
/// <list type="bullet">
/// <item>A rail whose breaker is open, killed, or half-open with a trial already running is skipped.</item>
/// <item><see cref="RailUnavailableException"/> counts against the rail's platform-wide breaker
/// and moves on; <see cref="RailAccountRejectedException"/> turns the rail off for this developer
/// only (<see cref="BreakerOptions.AccountRejectionTtl"/>) and moves on.</item>
/// <item>Anything else, such as a failed payout-config check, is not a rail failure: it is thrown,
/// with no failover (payments.md §8.2).</item>
/// <item>Rails stop being tried once <see cref="PaymentOptions.CheckoutBudget"/> has passed.</item>
/// </list>
/// When a layer lands on a different rail from the developer's last checkout, that switch is a
/// ledger row and, at most once an hour per rail and direction, an email to the developer
/// (payments.md §8.4). Checkout never fails while any healthy rail exists.
/// </summary>
public sealed partial class CheckoutRails(
    PaymentService payments,
    RailHealth health,
    IEnumerable<IPaymentRail> rails,
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    IOutbox outbox,
    IOptionsMonitor<PaymentOptions> options,
    TimeProvider time,
    ILogger<CheckoutRails> logger)
{
    public const string RouteEntryType = "rail.route";
    public const string RouteSubjectType = "developer-rail";
    public const string SwitchedMessageType = "developer.rail-switched";

    private static readonly TimeSpan _noticeInterval = TimeSpan.FromHours(1);

    private readonly Dictionary<RailId, IPaymentRail> _rails = rails.ToDictionary(r => r.Id);

    /// <summary>
    /// Creates the payment requests for an order of <paramref name="orderValue"/> (USD, for the
    /// on-chain minimum) and <paramref name="amount"/>. On-chain amounts round <b>up</b> to whole
    /// satoshis, so the developer is never paid less than the price.
    /// </summary>
    public async Task<CheckoutInvoices> CreateAsync(
        DeveloperRailPlan plan, Money orderValue, MilliSats amount, string orderRef, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(orderValue);
        if (orderValue.Currency != Currency.Usd || orderValue.MinorUnits <= 0)
        {
            throw new ArgumentException("Order values are positive USD amounts (project.md §4.3, P5).", nameof(orderValue));
        }

        var settings = options.CurrentValue;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(settings.CheckoutBudget);

        RailInvoice? onChain = null;
        if (orderValue.MinorUnits >= settings.OnChainMinimumUsdCents)
        {
            var whole = amount.ToSats(RoundingRule.Up).ToMilliSats();
            onChain = await TryLayerAsync(plan, plan.OnChain, RailLayer.OnChain, whole, orderRef, correlationId, budget.Token, cancellationToken).ConfigureAwait(false);
        }

        var lightning = await TryLayerAsync(plan, plan.Lightning, RailLayer.Lightning, amount, orderRef, correlationId, budget.Token, cancellationToken).ConfigureAwait(false);
        if (onChain is null && lightning is null)
        {
            LogNoRail(logger, plan.DeveloperId);
            throw new NoHealthyRailException();
        }

        return new CheckoutInvoices(onChain, lightning);
    }

    private async Task<RailInvoice?> TryLayerAsync(
        DeveloperRailPlan plan, IReadOnlyList<RailChoice> choices, RailLayer layer, MilliSats amount, string orderRef, string correlationId,
        CancellationToken budget, CancellationToken caller)
    {
        var skipped = new List<string>();
        foreach (var choice in choices)
        {
            if (!_rails.TryGetValue(choice.Rail, out var rail) || rail.Layer != layer)
            {
                skipped.Add($"{choice.Rail}: not available here");
                continue;
            }

            if (health.IsRejected(plan.DeveloperId, rail.Id))
            {
                skipped.Add($"{rail.Id}: account rejected");
                continue;
            }

            if (budget.IsCancellationRequested)
            {
                skipped.Add($"{rail.Id}: checkout budget spent");
                continue;
            }

            if (!health.TryAcquire(rail.Id))
            {
                skipped.Add($"{rail.Id}: breaker open");
                continue;
            }

            var settled = false;
            try
            {
                var invoice = await payments.CreateAsync(new RailRoute(rail, choice.Account), orderRef, amount, correlationId, budget).ConfigureAwait(false);
                health.RecordSuccess(rail.Id);
                settled = true;
                await RecordRouteAsync(plan, choices, layer, rail.Id, skipped, correlationId, caller).ConfigureAwait(false);
                return invoice;
            }
            catch (RailUnavailableException ex)
            {
                health.RecordFailure(rail.Id, ex.Kind);
                settled = true;
                skipped.Add($"{rail.Id}: unavailable");
            }
            catch (RailAccountRejectedException)
            {
                health.RejectAccount(plan.DeveloperId, rail.Id);
                skipped.Add($"{rail.Id}: account rejected");
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !caller.IsCancellationRequested)
            {
                // Out of time: the rail didn't answer, which counts against it.
                health.RecordFailure(rail.Id, RailFailureKind.Transient);
                settled = true;
                skipped.Add($"{rail.Id}: checkout budget spent");
            }
            finally
            {
                if (!settled)
                {
                    health.Abandon(rail.Id);
                }
            }
        }

        return null;
    }

    private async Task RecordRouteAsync(
        DeveloperRailPlan plan, IReadOnlyList<RailChoice> choices, RailLayer layer, RailId chosen, List<string> skipped, string correlationId, CancellationToken cancellationToken)
    {
        var subject = $"{plan.DeveloperId}:{layer}";
        var last = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.EntryType == RouteEntryType && e.SubjectType == RouteSubjectType && e.SubjectId == subject)
            .OrderByDescending(e => e.Id)
            .Select(e => e.NextState)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var previous = last ?? choices[0].Rail.Value;
        if (previous == chosen.Value)
        {
            return;
        }

        var now = time.GetUtcNow();
        var since = now - _noticeInterval;
        var noticeSent = await db.LedgerEntries.AsNoTracking()
            .AnyAsync(e => e.EntryType == RouteEntryType && e.SubjectType == RouteSubjectType && e.SubjectId == subject
                && e.PreviousState == previous && e.NextState == chosen.Value && e.OccurredAt >= since, cancellationToken)
            .ConfigureAwait(false);
        var reason = skipped.Count == 0 ? "first choice available again" : string.Join("; ", skipped);
        try
        {
            await unitOfWork.ExecuteAsync(
                async ct =>
                {
                    await ledger.AppendAsync(
                        new LedgerEntry
                        {
                            OccurredAt = now,
                            EntryType = RouteEntryType,
                            SubjectType = RouteSubjectType,
                            SubjectId = subject,
                            PreviousState = previous,
                            NextState = chosen.Value,
                            Source = "checkout",
                            Actor = PaymentService.SystemActor,
                            Reason = Truncate(reason),
                            CorrelationId = correlationId,
                            IdempotencyKey = $"rail-route:{correlationId}:{layer}",
                        },
                        ct).ConfigureAwait(false);
                    if (!noticeSent)
                    {
                        outbox.Add(
                            SwitchedMessageType,
                            JsonSerializer.Serialize(new RailSwitched(plan.DeveloperId, layer.ToString(), previous, chosen.Value, now)),
                            correlationId);
                    }
                },
                cancellationToken).ConfigureAwait(false);
            LogSwitched(logger, plan.DeveloperId, layer, previous, chosen.Value);
        }
        catch (DuplicateLedgerEntryException)
        {
            // Same checkout recorded already (a retry).
        }
    }

    private static string Truncate(string reason) =>
        reason.Length <= LedgerEntry.MaxReasonLength ? reason : reason[..LedgerEntry.MaxReasonLength];

    /// <summary>The outbox payload for <see cref="SwitchedMessageType"/>.</summary>
    internal sealed record RailSwitched(string DeveloperId, string Layer, string From, string To, DateTimeOffset At);

    [LoggerMessage(Level = LogLevel.Error, Message = "Checkout for developer {DeveloperId} found no rail that could take the payment.")]
    private static partial void LogNoRail(ILogger logger, string developerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Developer {DeveloperId} {Layer} checkout moved from {From} to {To}.")]
    private static partial void LogSwitched(ILogger logger, string developerId, RailLayer layer, string from, string to);
}
