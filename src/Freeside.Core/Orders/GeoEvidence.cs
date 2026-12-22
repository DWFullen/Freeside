namespace Freeside.Core.Orders;

/// <summary>Where an IP address maps to: ISO 3166-1 alpha-2 country and, in the US, the two-letter state.</summary>
public sealed record GeoEvidence(string Source, string? Country, string? Region)
{
    public static GeoEvidence Unknown(string source) => new(source, null, null);
}

public enum GeoDecision
{
    Accept = 1,

    /// <summary>The address is in the US but another state than declared: accepted (people travel), recorded.</summary>
    AcceptStateDiffers = 2,

    /// <summary>The address is outside the US: refused (P5).</summary>
    Refuse = 3,
}

/// <summary>
/// The written rule for declared state versus IP evidence (#97; project.md P5, §6). The declared
/// state and ZIP are required and source the tax. IP evidence can only refuse: an address that
/// maps outside the US is refused. Unknown evidence (no locator, Tor, a VPN the locator can't place)
/// is accepted on the declaration, so private browsing still works (AGENTS.md §4.10). A US address
/// in another state is accepted and recorded for review of tax sourcing.
/// </summary>
public static class GeoRule
{
    public static GeoDecision Decide(string declaredState, GeoEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.Country is null)
        {
            return GeoDecision.Accept;
        }

        if (!string.Equals(evidence.Country, "US", StringComparison.Ordinal))
        {
            return GeoDecision.Refuse;
        }

        return evidence.Region is null || string.Equals(evidence.Region, declaredState, StringComparison.OrdinalIgnoreCase)
            ? GeoDecision.Accept
            : GeoDecision.AcceptStateDiffers;
    }
}
