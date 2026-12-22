using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Observability;

/// <summary>
/// The one correlation ID of a sale (#122; AGENTS.md §7.5). Checkout mints it on the order; it
/// rides in the rail invoice's metadata, comes back on the webhook into the inbox row, and is on
/// every ledger entry for the invoice, the order, the entitlement and each download row. Logs carry
/// it as the <see cref="Key"/> scope, the same key the queue processor uses.
/// </summary>
public static class Correlation
{
    public const string Key = "CorrelationId";

    /// <summary>Starts a log scope for <paramref name="correlationId"/>; a no-op when it is null or empty.</summary>
    public static IDisposable? Begin(ILogger logger, string? correlationId)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return string.IsNullOrEmpty(correlationId)
            ? null
            : logger.BeginScope(new Dictionary<string, object?> { [Key] = correlationId });
    }
}
