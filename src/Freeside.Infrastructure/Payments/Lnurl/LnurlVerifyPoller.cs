using System.Text.Json;
using Freeside.Core.Messaging;
using Freeside.Core.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Payments.Lnurl;

/// <summary>
/// Polls the <c>verify</c> URL of every open LUD-21 invoice (#93). LNURL has no webhooks, so a
/// change the poll sees becomes an inbox event, deduplicated on the invoice and its new state;
/// <see cref="LnurlVerifyInboxHandler"/> then re-fetches it through <see cref="PaymentService"/>,
/// as for any other rail (AGENTS.md §4.6). Runs in the worker.
/// </summary>
internal sealed class LnurlVerifyPoller(
    IServiceScopeFactory scopes,
    IOptionsMonitor<LnurlOptions> options,
    TimeProvider time,
    ILogger<LnurlVerifyPoller> logger) : BackgroundService
{
    public const string MessageType = "invoice-changed";

    private static readonly PaymentState[] _open = [PaymentState.AwaitingPayment, PaymentState.PaymentSeen, PaymentState.Confirming];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LnurlPollLog.PollFailed(logger, ex.GetType().Name);
            }

            try
            {
                await Task.Delay(options.CurrentValue.PollInterval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass over the open invoices. Returns how many changes it put in the inbox.</summary>
    internal async Task<int> PollOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreesideDbContext>();
        var rail = scope.ServiceProvider.GetServices<IPaymentRail>().FirstOrDefault(r => r.Id == RailId.LnurlVerify);
        if (rail is null)
        {
            return 0;
        }

        var rows = await db.RailInvoices.AsNoTracking()
            .Where(r => r.Rail == RailId.LnurlVerify.Value && _open.Contains(r.State) && !r.NeedsReview)
            .OrderBy(r => r.Id)
            .Take(500)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var inbox = scope.ServiceProvider.GetRequiredService<IInbox>();
        var changes = 0;
        foreach (var row in rows)
        {
            RailInvoiceSnapshot snapshot;
            try
            {
                snapshot = await rail.GetAsync(row.Ref, cancellationToken).ConfigureAwait(false);
            }
            catch (RailAccountRejectedException)
            {
                continue; // Logged by the rail; tried again on the next pass.
            }

            if (snapshot.State == RailInvoiceState.New)
            {
                continue;
            }

            var payload = JsonSerializer.Serialize(new Change(row.Account, row.ExternalId, snapshot.State.ToString()));
            if (await inbox.AcceptAsync(RailId.LnurlVerify.Value, $"{row.ExternalId}:{(int)snapshot.State}", MessageType, payload, row.CorrelationId, cancellationToken).ConfigureAwait(false))
            {
                changes++;
            }
        }

        return changes;
    }

    internal sealed record Change(string Account, string PaymentHash, string Seen);
}

/// <summary>Re-fetches a LUD-21 invoice the poller saw change (#93).</summary>
internal sealed class LnurlVerifyInboxHandler(PaymentService payments) : IInboxHandler
{
    public string Source => RailId.LnurlVerify.Value;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var change = JsonSerializer.Deserialize<LnurlVerifyPoller.Change>(message.Payload)
            ?? throw new InvalidOperationException($"Inbox message {message.Id} has no payload.");
        await payments.RefreshAsync(
            new RailInvoiceRef(RailId.LnurlVerify, change.Account, change.PaymentHash),
            "lnurl-verify-poll",
            message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
    }
}

internal static partial class LnurlPollLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Polling LUD-21 invoices failed ({ErrorType}); trying again next interval.")]
    public static partial void PollFailed(ILogger logger, string errorType);
}
