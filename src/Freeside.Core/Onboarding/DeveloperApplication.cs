using Freeside.Core.Catalog;

namespace Freeside.Core.Onboarding;

public enum ApplicationStatus
{
    /// <summary>Being filled in: checks still outstanding.</summary>
    Open = 1,

    /// <summary>Submitted with a flag; an operator decides (project.md §5).</summary>
    InReview = 2,

    /// <summary>A developer profile exists.</summary>
    Approved = 3,

    /// <summary>Refused by an operator. The account may apply again.</summary>
    Rejected = 4,
}

/// <summary>Why an application goes to a person rather than straight through (project.md §5, Account stage).</summary>
public static class ReviewReasons
{
    public const string DisposableEmail = "disposable-email";
    public const string EmailDomainMismatch = "email-domain-mismatch";
}

/// <summary>
/// A developer's self-serve application (#75; project.md §3.3, §5). It goes through on its own
/// once the account's email is confirmed, a passkey is enrolled, the site is verified and the
/// current agreement is accepted, unless a check flags it for review.
/// </summary>
public sealed class DeveloperApplication
{
    public const int MaxSiteLength = 253;
    public const int MaxDecisionNoteLength = 500;

    private string[] _reviewReasons = [];

    private DeveloperApplication()
    {
        Slug = DisplayName = Site = SiteToken = "";
    }

    public DeveloperApplication(Guid id, Guid accountId, string slug, string displayName, string site, string siteToken, DateTimeOffset now)
    {
        if (id == Guid.Empty || accountId == Guid.Empty)
        {
            throw new ArgumentException("An application needs an ID and an account.");
        }

        Id = id;
        AccountId = accountId;
        Slug = Slugs.RequireDeveloper(slug);
        DisplayName = Text.Required(displayName, Developer.MaxDisplayNameLength, nameof(displayName));
        Site = site;
        SiteToken = siteToken;
        Status = ApplicationStatus.Open;
        CreatedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    public Guid Id { get; private set; }

    public Guid AccountId { get; private set; }

    public string Slug { get; private set; }

    public string DisplayName { get; private set; }

    /// <summary>The HTTPS host the developer controls: their domain, or any host they can publish to (payments.md §5.2).</summary>
    public string Site { get; private set; }

    /// <summary>The random value the developer publishes on <see cref="Site"/> to prove control. Public by design.</summary>
    public string SiteToken { get; private set; }

    public DateTimeOffset? SiteVerifiedAt { get; private set; }

    public string? AgreementVersion { get; private set; }

    public DateTimeOffset? AgreementAcceptedAt { get; private set; }

    public ApplicationStatus Status { get; private set; }

    public IReadOnlyList<string> ReviewReasons => _reviewReasons;

    public DateTimeOffset? SubmittedAt { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    /// <summary><c>automatic</c>, or the operator who decided.</summary>
    public string? DecidedBy { get; private set; }

    public string? DecisionNote { get; private set; }

    public Guid? DeveloperId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsLive => Status is ApplicationStatus.Open or ApplicationStatus.InReview;

    /// <summary>Changing the site discards its verification: a new token must be published.</summary>
    public void Edit(string slug, string displayName, string site, string siteToken, DateTimeOffset now)
    {
        RequireStatus(ApplicationStatus.Open);
        Slug = Slugs.RequireDeveloper(slug);
        DisplayName = Text.Required(displayName, Developer.MaxDisplayNameLength, nameof(displayName));
        if (!string.Equals(site, Site, StringComparison.Ordinal))
        {
            Site = site;
            SiteToken = siteToken;
            SiteVerifiedAt = null;
        }

        UpdatedAt = Text.Utc(now, nameof(now));
    }

    public void MarkSiteVerified(DateTimeOffset now)
    {
        RequireStatus(ApplicationStatus.Open);
        SiteVerifiedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    public void AcceptAgreement(string version, DateTimeOffset now)
    {
        RequireStatus(ApplicationStatus.Open);
        AgreementVersion = Text.Required(version, 64, nameof(version));
        AgreementAcceptedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    /// <summary>Submits: straight to approval with no flags, otherwise to review.</summary>
    public void Submit(IReadOnlyCollection<string> reviewReasons, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(reviewReasons);
        RequireStatus(ApplicationStatus.Open);
        if (SiteVerifiedAt is null || AgreementAcceptedAt is null)
        {
            throw new InvalidOperationException("The site must be verified and the agreement accepted first.");
        }

        _reviewReasons = [.. reviewReasons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        SubmittedAt = UpdatedAt = Text.Utc(now, nameof(now));
        Status = _reviewReasons.Length == 0 ? ApplicationStatus.Open : ApplicationStatus.InReview;
    }

    public void Approve(Guid developerId, string decidedBy, string? note, DateTimeOffset now)
    {
        if (Status is not (ApplicationStatus.Open or ApplicationStatus.InReview) || SubmittedAt is null)
        {
            throw new InvalidOperationException("Only a submitted application can be approved.");
        }

        Decide(ApplicationStatus.Approved, decidedBy, note, now);
        DeveloperId = developerId;
    }

    public void Reject(string decidedBy, string note, DateTimeOffset now)
    {
        RequireStatus(ApplicationStatus.InReview);
        Decide(ApplicationStatus.Rejected, decidedBy, Text.Required(note, MaxDecisionNoteLength, nameof(note)), now);
    }

    private void Decide(ApplicationStatus status, string decidedBy, string? note, DateTimeOffset now)
    {
        Status = status;
        DecidedBy = Text.Required(decidedBy, 64, nameof(decidedBy));
        DecisionNote = note is null ? null : Text.Required(note, MaxDecisionNoteLength, nameof(note));
        DecidedAt = UpdatedAt = Text.Utc(now, nameof(now));
    }

    private void RequireStatus(ApplicationStatus status)
    {
        if (Status != status)
        {
            throw new InvalidOperationException($"The application is {Status}, not {status}.");
        }
    }
}
