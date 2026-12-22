namespace Freeside.Infrastructure.Onboarding;

/// <summary>
/// The developer agreement an applicant accepts (#75). The text is a draft until counsel signs off
/// (#126): PLACEHOLDER(developer-agreement). A new version means new acceptance; the version a
/// developer accepted is stored with the time on their application and in the ledger.
/// </summary>
public static class DeveloperAgreement
{
    public const string CurrentVersion = "draft-2026-12-22";

    /// <summary>The points the draft commits to; the full text comes with #126.</summary>
    public static readonly IReadOnlyList<string> Summary =
    [
        "You own or have licensed everything you upload, and you will answer DMCA notices.",
        "Buyers pay you directly. Freeside never holds your sale proceeds (P1).",
        "You authorize Freeside's 12% revenue share and $100 listing fee, collected through your fee account.",
        "Buyers keep permanent access to builds they bought, even if you delist or close your account (P3).",
        "You honor refund requests within 30 days of purchase, even after download (§4.7).",
        "Your titles follow the published content standards. Freeside does not adopt any intermediary's content rules (P10).",
        "You are responsible for your own sales tax until Freeside tells you otherwise.",
    ];
}
