using System.Globalization;
using Freeside.Core.Email;
using Freeside.Infrastructure.Fees;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>Emails the developer about a payout change waiting out its delay, with the cancel link (#86).</summary>
internal sealed class PayoutChangeEmailHandler(FreesideDbContext db, IEmailSender sender) : FeeNoticeEmailHandler<PayoutConfigs.ChangePending>(db, sender)
{
    public override string MessageType => PayoutConfigs.ChangePendingMessageType;

    protected override Guid DeveloperOf(PayoutConfigs.ChangePending notice) => notice.DeveloperId;

    protected override (string Subject, string Body) Compose(PayoutConfigs.ChangePending notice) => (
        "Freeside: your payout settings are changing",
        $"""
        New payout settings (version {notice.Seq}) were signed with your Nostr key and take effect on {notice.NotBefore.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. Until then, your current settings stay in place.

        If you didn't make this change, cancel it now:
        {notice.CancelUrl}

        Cancelling doesn't need your Nostr key. It also locks payout changes until Freeside reviews them with you.
        """);
}
