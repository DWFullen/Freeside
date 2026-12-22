namespace Freeside.Core.Catalog;

/// <summary>The platform's refund floor (project.md §4.7, D3): 30 days from purchase, even after download and play.</summary>
public static class RefundPolicy
{
    public const int FloorDays = 30;
}
