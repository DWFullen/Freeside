using System.Text.Json;
using Freeside.Core.Email;
using Freeside.Core.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeside.Infrastructure.Payments;

/// <summary>
/// Tells a developer their checkout moved to another payout rail (payments.md §8.4), by email to
/// the account's confirmed address. A developer without one isn't emailed; the switch is still in
/// the ledger and on their dashboard. Payout-config notices by Nostr come with P4 signing.
/// </summary>
internal sealed partial class RailSwitchedEmailHandler(
    FreesideDbContext db,
    IEmailSender sender,
    ILogger<RailSwitchedEmailHandler> logger) : IOutboxHandler
{
    public string MessageType => CheckoutRails.SwitchedMessageType;

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var change = JsonSerializer.Deserialize<CheckoutRails.RailSwitched>(message.Payload)
            ?? throw new InvalidOperationException("Empty rail-switched message.");
        if (!Guid.TryParse(change.DeveloperId, out var developerId))
        {
            LogNoAddress(logger, change.DeveloperId);
            return;
        }

        var to = await (
                from developer in db.Developers.AsNoTracking()
                join user in db.Users.AsNoTracking() on developer.AccountId equals user.Id
                where developer.Id == developerId && user.EmailConfirmed && user.Email != null
                select user.Email)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (to is null)
        {
            LogNoAddress(logger, change.DeveloperId);
            return;
        }

        await sender.SendAsync(
            new EmailMessage(
                to,
                $"Freeside: your {Describe(change.Layer)} payments now go to {Name(change.To)}",
                $"""
                Since {change.At:yyyy-MM-dd HH:mm} UTC, new {Describe(change.Layer)} payments for your sales go to {Name(change.To)} instead of {Name(change.From)}.

                Checkout moves between your payout destinations by itself when one can't take payments, and moves back once it can. Buyers can still pay you; nothing is needed from you unless you didn't expect {Name(change.From)} to stop working. Check its account if so.

                Invoices already created on {Name(change.From)} stay valid.
                """),
            cancellationToken).ConfigureAwait(false);
    }

    private static string Describe(string layer) => layer == "OnChain" ? "on-chain" : "Lightning";

    private static string Name(string rail) => rail switch
    {
        "strike" => "your Strike account",
        "lnurl-verify" => "your Lightning Address",
        "btcpay-onchain" => "your on-chain wallet (xpub)",
        _ => rail,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Developer {DeveloperId} has no confirmed email; rail switch not emailed.")]
    private static partial void LogNoAddress(ILogger logger, string developerId);
}
