using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Freeside.Infrastructure.Messaging;

/// <summary>
/// Clears finished queue rows by calling <c>queue_cleanup(batch)</c> (#135). The function runs as
/// <c>freeside_queue_cleanup</c> and holds the whole schedule; this class only decides how often
/// and in what batch size. Each call is its own short transaction, so cleanup never holds locks
/// long enough to slow the queues down, and it never touches Pending or Running rows.
/// </summary>
internal sealed class QueueCleanup(NpgsqlDataSource dataSource)
{
    public const int BatchSize = 1000;

    /// <summary>A cap per run, so a large backlog is cleared over several runs (1,000 calls).</summary>
    public const int MaxCallsPerRun = 1000;

    /// <summary>Calls the function until a call changes nothing. Returns the rows changed.</summary>
    public async Task<long> RunAsync(CancellationToken cancellationToken, int batchSize = BatchSize)
    {
        long total = 0;
        for (var call = 0; call < MaxCallsPerRun; call++)
        {
            await using var command = dataSource.CreateCommand("SELECT queue_cleanup(@batch)");
            command.Parameters.AddWithValue("batch", batchSize);
            var changed = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            total += changed;
            if (changed == 0)
            {
                break;
            }
        }

        return total;
    }
}

internal sealed partial class QueueCleanupService(QueueCleanup cleanup, TimeProvider time, ILogger<QueueCleanupService> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var changed = await cleanup.RunAsync(stoppingToken).ConfigureAwait(false);
                if (changed > 0)
                {
                    LogCleared(logger, changed);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(Every, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Queue cleanup cleared or deleted {Rows} finished rows.")]
    private static partial void LogCleared(ILogger logger, long rows);

    [LoggerMessage(Level = LogLevel.Error, Message = "Queue cleanup failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
