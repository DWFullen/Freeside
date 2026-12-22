namespace Freeside.Core.Catalog;

/// <summary>
/// The platform's refund rules (project.md §4.7, D3): a 30-day floor from purchase, even after
/// download and play, and the abuse controls that turn automatic eligibility into the developer's
/// discretion.
/// </summary>
public static class RefundPolicy
{
    public const int FloorDays = 30;

    /// <summary>More than this many refunds in <see cref="AbuseWindowDays"/> loses automatic eligibility.</summary>
    public const int MaxRefundsInWindow = 3;

    public const int AbuseWindowDays = 90;

    /// <summary>A refund rate above this (in basis points) loses automatic eligibility…</summary>
    public const int MaxRefundRateBps = 2_500;

    /// <summary>…once the buyer has made at least this many purchases in the window, so one refund of a first purchase isn't "100%".</summary>
    public const int MinPurchasesForRate = 4;

    /// <summary>
    /// Whether a buyer keeps automatic eligibility, given their refunds and purchases in the last
    /// <see cref="AbuseWindowDays"/> days, not counting the request being made.
    /// </summary>
    public static bool InGoodStanding(int refunds, int purchases)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(refunds);
        ArgumentOutOfRangeException.ThrowIfNegative(purchases);
        if (refunds + 1 > MaxRefundsInWindow)
        {
            return false;
        }

        return purchases < MinPurchasesForRate || (long)(refunds + 1) * 10_000 <= (long)purchases * MaxRefundRateBps;
    }
}
