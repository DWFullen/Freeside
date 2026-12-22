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

internal sealed class PoolLowEmailHandler(FreesideDbContext db, IEmailSender sender, Microsoft.Extensions.Options.IOptions<Accounts.AuthOptions> auth)
    : FeeNoticeEmailHandler<FeeStanding.PoolLow>(db, sender)
{
    public override string MessageType => FeeStanding.PoolLowMessageType;

    protected override Guid DeveloperOf(FeeStanding.PoolLow notice) => notice.DeveloperId;

    protected override (string Subject, string Body) Compose(FeeStanding.PoolLow notice)
    {
        // The worker learns the site's origin from Auth:PublicOrigin; without it the link is relative.
        var link = string.IsNullOrEmpty(auth.Value.PublicOrigin)
            ? FeeLinks.TopUp(new Uri("https://freeside.invalid"), notice.TopUpMinor)["https://freeside.invalid".Length..]
            : FeeLinks.TopUp(auth.Value.GetPublicOrigin(), notice.TopUpMinor);
        var subject = notice.Level == PoolLevel.Empty
            ? "Freeside: your prepaid fee pool is empty"
            : $"Freeside: your prepaid fee pool is down to {Usd(Math.Max(0, notice.BalanceMinor))}";
        var state = notice.Level == PoolLevel.Empty
            ? $"Your prepaid fee pool is empty. New sales now draw on your {Usd(notice.GraceMinor)} grace allowance; once that is used, new sales pause until you top up or link a bank account."
            : $"Your prepaid fee pool is at {Usd(notice.BalanceMinor)}, against a target of {Usd(notice.TargetMinor)}.";
        return (subject, $"""
            {state}

            Top up {Usd(notice.TopUpMinor)} with bitcoin in one tap: {link}

            Or link a bank account for ACH collection, and the pool can stay at zero. Buyers who already own your titles keep them whatever happens.
            """);
    }
}

/// <summary>Links into the developer fee page.</summary>
public static class FeeLinks
{
    /// <summary>The fee page with the top-up form filled in, rounded up to whole dollars within the top-up limits. Paying still takes one tap and a POST.</summary>
    public static string TopUp(Uri publicOrigin, long usdCents)
    {
        ArgumentNullException.ThrowIfNull(publicOrigin);
        var dollars = Math.Clamp((usdCents + 99) / 100, PlatformPayments.MinTopUp.MinorUnits / 100, PlatformPayments.MaxTopUp.MinorUnits / 100);
        return new Uri(publicOrigin, $"/developer/fees?topup={dollars}#top-up").ToString();
    }
}
