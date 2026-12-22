using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Refunds;

public static class RefundServiceCollectionExtensions
{
    /// <summary>The worker's refund pass: completes sent refunds nobody disputed (#118), and runs the SLA (#119).</summary>
    public static IServiceCollection AddFreesideRefundWorker(this IServiceCollection services)
    {
        // The web app registers these with checkout; the worker needs them for its own pass.
        services.TryAddScoped<RefundExecution>();
        services.TryAddScoped<RefundSla>();
        services.AddHostedService<RefundSweepService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Core.Messaging.IOutboxHandler, RefundSlaWarningEmailHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Core.Messaging.IOutboxHandler, RefundStrikeEmailHandler>());
        return services;
    }
}

/// <summary>Runs the refund pass hourly in the worker.</summary>
internal sealed partial class RefundSweepService(IServiceScopeFactory scopes, TimeProvider time, ILogger<RefundSweepService> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var completed = await scope.ServiceProvider.GetRequiredService<RefundExecution>().ConfirmDueAsync(stoppingToken).ConfigureAwait(false);
                if (completed > 0)
                {
                    LogCompleted(logger, completed);
                }

                await scope.ServiceProvider.GetRequiredService<RefundSla>().RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }

            await Task.Delay(Every, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Completed {Count} sent refunds nobody disputed.")]
    private static partial void LogCompleted(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "The refund pass failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
