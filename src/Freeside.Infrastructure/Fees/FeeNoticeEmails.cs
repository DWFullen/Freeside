using System.Globalization;
using System.Text.Json;
using Freeside.Core.Email;
using Freeside.Core.Messaging;
using Freeside.Core.Monetary;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Fees;

/// <summary>Emails a developer about their fee account (#112, #113), at the account's confirmed address.</summary>
internal abstract class FeeNoticeEmailHandler<T>(FreesideDbContext db, IEmailSender sender) : IOutboxHandler
{
    public abstract string MessageType { get; }

    public async Task HandleAsync(WorkItem message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var notice = JsonSerializer.Deserialize<T>(message.Payload) ?? throw new InvalidOperationException($"Empty {MessageType} message.");
        var developerId = DeveloperOf(notice);
        var to = await (
                from developer in db.Developers.AsNoTracking()
                join user in db.Users.AsNoTracking() on developer.AccountId equals user.Id
                where developer.Id == developerId && user.EmailConfirmed && user.Email != null
                select user.Email)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (to is null)
        {
            // No confirmed address: the notice is still on the ledger and the fee page.
            return;
        }

        var (subject, body) = Compose(notice);
        await sender.SendAsync(new EmailMessage(to, subject, body), cancellationToken).ConfigureAwait(false);
    }

    protected static string Usd(long cents) => new Money(cents, Currency.Usd).ToString();

    protected abstract Guid DeveloperOf(T notice);

    protected abstract (string Subject, string Body) Compose(T notice);
}

internal sealed class DebitAnnouncedEmailHandler(FreesideDbContext db, IEmailSender sender) : FeeNoticeEmailHandler<FeeDebits.DebitAnnounced>(db, sender)
{
    public override string MessageType => FeeDebits.AnnouncedMessageType;

    protected override Guid DeveloperOf(FeeDebits.DebitAnnounced notice) => notice.DeveloperId;

    protected override (string Subject, string Body) Compose(FeeDebits.DebitAnnounced notice) => (
        $"Freeside: we'll debit {Usd(notice.AmountMinor)} for fees on {notice.DebitOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
        $"""
        On {notice.DebitOn.ToString("dddd, MMMM d, yyyy", CultureInfo.InvariantCulture)}, Freeside will debit up to {Usd(notice.AmountMinor)} from your linked bank account for platform fees, under the authorization you gave.{(notice.Attempt > 1 ? $" This is attempt {notice.Attempt}, after the last debit was returned for insufficient funds." : "")}

        If you pay these fees another way before then (a prepaid top-up, for example), the debit is reduced or skipped.

        Your buyers aren't affected. If you didn't expect this, check your fee account at /developer/fees.
        """);
}

internal sealed class DebitReturnedEmailHandler(FreesideDbContext db, IEmailSender sender) : FeeNoticeEmailHandler<FeeDebits.DebitReturned>(db, sender)
{
    public override string MessageType => FeeDebits.ReturnedMessageType;

    protected override Guid DeveloperOf(FeeDebits.DebitReturned notice) => notice.DeveloperId;

    protected override (string Subject, string Body) Compose(FeeDebits.DebitReturned notice) => (
        $"Freeside: your fee debit of {Usd(notice.AmountMinor)} was returned ({notice.Code})",
        $"""
        Your bank returned Freeside's debit of {Usd(notice.AmountMinor)} for platform fees with code {notice.Code}.

        What happens next: {notice.Handling}.

        You can pay the fees now with a bitcoin top-up, or link a bank account again, at /developer/fees. Buyers who already own your titles keep them whatever happens.
        """);
}

internal sealed class SalesPausedEmailHandler(FreesideDbContext db, IEmailSender sender) : FeeNoticeEmailHandler<SalesPauses.SalesPaused>(db, sender)
{
    public override string MessageType => SalesPauses.PausedMessageType;

    protected override Guid DeveloperOf(SalesPauses.SalesPaused notice) => notice.DeveloperId;

    protected override (string Subject, string Body) Compose(SalesPauses.SalesPaused notice) => (
        "Freeside: new sales of your titles are paused",
        $"""
        New sales of your titles are paused: {notice.Detail}.

        Buyers who already own your titles keep them and can still download every build. Sales resume once this is resolved; see /developer/fees.
        """);
}
