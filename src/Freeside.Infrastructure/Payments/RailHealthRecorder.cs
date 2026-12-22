using System.Diagnostics;
using System.Globalization;
using Freeside.Core.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Payments;

/// <summary>
/// Keeps this process's <see cref="RailHealth"/> in step with every other process (#137). Every
/// <see cref="Interval"/>, and once more on shutdown, it offers this process's breaker transitions
/// and account rejections to <see cref="SharedRailHealth"/>, then adopts the shared breakers and
/// rejections. A transition that becomes a shared switch is one ledger row (payments.md §8.4) and
/// one log line for the ops alert. Each host runs one of these, and the first pass runs at startup,
/// so a restarted replica starts from the shared state rather than from closed breakers.
/// </summary>
internal sealed partial class RailHealthRecorder(
    RailHealth health,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<RailHealthRecorder> logger) : BackgroundService
{
    public const string EntryType = SharedRailHealth.EntryType;
    public const string SubjectType = SharedRailHealth.SubjectType;

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly string _process = $"{Environment.MachineName}/{Environment.ProcessId}/{Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await FlushAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>One pass. Returns how many of this process's transitions became shared switches.</summary>
    internal async Task<int> FlushAsync(CancellationToken cancellationToken)
    {
        var transitions = health.DrainTransitions();
        var rejections = health.DrainRejections();
        var switched = 0;
        try
        {
            using var scope = scopes.CreateScope();
            var shared = scope.ServiceProvider.GetRequiredService<SharedRailHealth>();
            for (var i = 0; i < transitions.Count; i++)
            {
                var transition = transitions[i];
                SharedSwitch? result;
                try
                {
                    result = await shared.OfferAsync(transition, _process, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogLocal(transitions.Skip(i).ToList());
                    LogNotShared(logger, transitions.Count - i, ex.GetType().Name);
                    break;
                }

                if (result is null)
                {
                    continue;
                }

                switched++;
                if (transition.To == BreakerState.Open)
                {
                    LogOpened(logger, transition.Rail.Value, transition.Reason);
                }
                else
                {
                    LogClosed(logger, transition.Rail.Value, transition.Reason);
                }
            }

            await shared.RejectAsync(rejections, cancellationToken).ConfigureAwait(false);
            foreach (var rail in await shared.AdoptAsync(health, cancellationToken).ConfigureAwait(false))
            {
                Observability.PaymentMetrics.Breaker(rail, health.GetState(rail));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Decisions carry on from this process's own memory until the database is back.
            LogNotSynced(logger, ex.GetType().Name);
        }

        return switched;
    }

    // Without the shared copy, each process's own transitions still reach the ops alert.
    private void LogLocal(IReadOnlyList<BreakerTransition> transitions)
    {
        foreach (var transition in transitions)
        {
            Observability.PaymentMetrics.Breaker(transition.Rail, transition.To);
            if (transition.To == BreakerState.Open)
            {
                LogOpened(logger, transition.Rail.Value, transition.Reason);
            }
            else
            {
                LogClosed(logger, transition.Rail.Value, transition.Reason);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Rail {Rail} breaker opened: {Reason}. Checkout is failing over to developers' backup rails.")]
    private static partial void LogOpened(ILogger logger, string rail, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rail {Rail} breaker closed: {Reason}.")]
    private static partial void LogClosed(ILogger logger, string rail, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Count} rail breaker transitions could not be shared or written to the ledger ({ErrorType}).")]
    private static partial void LogNotShared(ILogger logger, int count, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Rail health could not be synced with the shared copy ({ErrorType}).")]
    private static partial void LogNotSynced(ILogger logger, string errorType);
}
