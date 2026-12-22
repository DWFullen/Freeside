using System.Diagnostics;
using System.Globalization;
using Freeside.Core.Ledger;
using Freeside.Core.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Payments;

/// <summary>
/// Writes each breaker opening and closing to the ledger with the rail, reason and process
/// (payments.md §8.4), and logs it for the ops alert. Breakers live in each process's memory, so
/// each host runs one of these.
/// </summary>
internal sealed partial class RailHealthRecorder(
    RailHealth health,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<RailHealthRecorder> logger) : BackgroundService
{
    public const string EntryType = "rail.breaker";
    public const string SubjectType = "rail";

    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(5);

    private readonly string _process = $"{Environment.MachineName}/{Environment.ProcessId}/{Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)}";
    private long _sequence;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await FlushAsync(stoppingToken).ConfigureAwait(false);
        }

        await FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Records what's waiting. Returns how many transitions were written.</summary>
    internal async Task<int> FlushAsync(CancellationToken cancellationToken)
    {
        var transitions = health.DrainTransitions();
        if (transitions.Count == 0)
        {
            return 0;
        }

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

        try
        {
            using var scope = scopes.CreateScope();
            var ledger = scope.ServiceProvider.GetRequiredService<ILedgerWriter>();
            foreach (var transition in transitions)
            {
                var sequence = Interlocked.Increment(ref _sequence);
                await ledger.AppendAsync(
                    new LedgerEntry
                    {
                        OccurredAt = transition.At,
                        EntryType = EntryType,
                        SubjectType = SubjectType,
                        SubjectId = transition.Rail.Value,
                        PreviousState = transition.From.ToString(),
                        NextState = transition.To.ToString(),
                        Source = "rail-health",
                        Actor = PaymentService.SystemActor,
                        Reason = $"{transition.Reason} (process {_process})",
                        CorrelationId = $"rail-health:{_process}",
                        IdempotencyKey = $"rail-breaker:{_process}:{sequence.ToString(CultureInfo.InvariantCulture)}",
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The log lines above already carry the alert; the ledger rows are lost with this batch.
            LogNotRecorded(logger, transitions.Count, ex.GetType().Name);
            return 0;
        }

        return transitions.Count;
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Rail {Rail} breaker opened: {Reason}. Checkout is failing over to developers' backup rails.")]
    private static partial void LogOpened(ILogger logger, string rail, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rail {Rail} breaker closed: {Reason}.")]
    private static partial void LogClosed(ILogger logger, string rail, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Count} rail breaker transitions could not be written to the ledger ({ErrorType}).")]
    private static partial void LogNotRecorded(ILogger logger, int count, string errorType);
}
