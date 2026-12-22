using System.Net;
using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Onboarding;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Payouts.Signed;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Onboarding;

/// <summary>Why an application step was refused, in words for the applicant.</summary>
public sealed class ApplicationRefusedException(string message) : Exception(message);

public sealed class OnboardingOptions
{
    public const string SectionName = "Onboarding";

    /// <summary>More throwaway email domains, beyond the built-in list.</summary>
    public IReadOnlyList<string> DisposableEmailDomains { get; set; } = [];
}

/// <summary>
/// Developer applications (#75; project.md §3.3, §5, Account stage). The account must have a
/// confirmed email and at least one passkey (the P4 step-up needs it), prove control of an HTTPS
/// site, and accept the current agreement. A clean application is approved at once and creates
/// the developer; a flagged one waits for an operator. Every step is a ledger row.
/// </summary>
public sealed partial class DeveloperApplications(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    SiteVerifier verifier,
    IOptionsMonitor<SignedPayoutOptions> payouts,
    IOptionsMonitor<OnboardingOptions> options,
    TimeProvider time,
    ILogger<DeveloperApplications> logger)
{
    public const string EntryType = "developer.application";
    public const string SubjectType = "developer-application";
    public const string Automatic = "automatic";

    private const string _defaultHost = "freesidegames.com";

    /// <summary>The account's live or latest application, or null.</summary>
    public Task<DeveloperApplication?> CurrentAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        db.Set<DeveloperApplication>().AsNoTracking()
            .Where(a => a.AccountId == accountId)
            .OrderByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Starts an application, or edits the open one.</summary>
    public async Task<DeveloperApplication> SaveAsync(Guid accountId, string slug, string displayName, string site, CancellationToken cancellationToken = default)
    {
        var host = SiteVerifier.NormalizeHost(site, payouts.CurrentValue.Host ?? _defaultHost)
            ?? throw new ApplicationRefusedException("Enter a host name you control, like studio.example or yourname.github.io. It can't be an IP address or a Freeside address.");
        if (!Slugs.IsValid(slug))
        {
            throw new ApplicationRefusedException($"The storefront address must be {Slugs.MinLength} to {Slugs.MaxLength} lowercase letters, digits and single hyphens, and not a reserved word.");
        }

        if (string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > Developer.MaxDisplayNameLength)
        {
            throw new ApplicationRefusedException($"Enter a studio name of up to {Developer.MaxDisplayNameLength} characters.");
        }

        DeveloperApplication? application = null;
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                if (await db.Developers.AnyAsync(d => d.AccountId == accountId, ct).ConfigureAwait(false))
                {
                    throw new ApplicationRefusedException("This account is already a developer.");
                }

                application = await LiveAsync(accountId, ct).ConfigureAwait(false);
                if (application is { Status: ApplicationStatus.InReview })
                {
                    throw new ApplicationRefusedException("Your application is with a reviewer and can't be changed now.");
                }

                var taken = await db.Developers.AnyAsync(d => d.Slug == slug, ct).ConfigureAwait(false)
                    || await db.Set<DeveloperApplication>().AnyAsync(a => a.Slug == slug && a.AccountId != accountId && (a.Status == ApplicationStatus.Open || a.Status == ApplicationStatus.InReview), ct).ConfigureAwait(false);
                if (taken)
                {
                    throw new ApplicationRefusedException("That storefront address is taken.");
                }

                var now = time.GetUtcNow();
                if (application is null)
                {
                    application = new DeveloperApplication(Guid.NewGuid(), accountId, slug, displayName, host, SiteVerifier.NewToken(), now);
                    db.Add(application);
                    await AppendAsync(application, null, "started", accountId.ToString("D"), null, ct).ConfigureAwait(false);
                }
                else
                {
                    application.Edit(slug, displayName, host, SiteVerifier.NewToken(), now);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return application!;
    }

    /// <summary>Fetches the site's token file and records the result.</summary>
    public async Task<SiteCheck> VerifySiteAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var current = await LiveAsync(accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new ApplicationRefusedException("Start an application first.");
        if (current.SiteVerifiedAt is not null)
        {
            return SiteCheck.Verified;
        }

        var result = await verifier.CheckAsync(current.Site, current.SiteToken, cancellationToken).ConfigureAwait(false);
        if (result != SiteCheck.Verified)
        {
            return result;
        }

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var application = await LiveAsync(accountId, ct).ConfigureAwait(false);
                if (application is null || application.Site != current.Site || application.SiteToken != current.SiteToken || application.Status != ApplicationStatus.Open)
                {
                    throw new ApplicationRefusedException("The application changed while checking. Try again.");
                }

                application.MarkSiteVerified(time.GetUtcNow());
                await AppendAsync(application, null, "site-verified", accountId.ToString("D"), application.Site, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        return SiteCheck.Verified;
    }

    public Task AcceptAgreementAsync(Guid accountId, string version, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(version, DeveloperAgreement.CurrentVersion, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException("The agreement has changed. Read the current version and accept it.");
        }

        return unitOfWork.ExecuteAsync(
            async ct =>
            {
                var application = await LiveAsync(accountId, ct).ConfigureAwait(false) ?? throw new ApplicationRefusedException("Start an application first.");
                application.AcceptAgreement(version, time.GetUtcNow());
                await AppendAsync(application, null, "agreement-accepted", accountId.ToString("D"), version, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <summary>Submits; returns the developer's ID when it went straight through, or null when it went to review.</summary>
    public async Task<Guid?> SubmitAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        Guid? developerId = null;
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var application = await LiveAsync(accountId, ct).ConfigureAwait(false) ?? throw new ApplicationRefusedException("Start an application first.");
                if (application.Status != ApplicationStatus.Open)
                {
                    throw new ApplicationRefusedException("This application was already submitted.");
                }

                var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == accountId, ct).ConfigureAwait(false);
                if (user.Email is null || !user.EmailConfirmed)
                {
                    throw new ApplicationRefusedException("Sign in with an email address first: developers need one for notices.");
                }

                if (!await db.Set<IdentityUserPasskey<Guid>>().AnyAsync(p => p.UserId == accountId, ct).ConfigureAwait(false))
                {
                    throw new ApplicationRefusedException("Add a passkey to your account first. Developers need one to approve payout changes.");
                }

                if (application.SiteVerifiedAt is null)
                {
                    throw new ApplicationRefusedException("Verify your site first.");
                }

                if (application.AgreementVersion != DeveloperAgreement.CurrentVersion)
                {
                    throw new ApplicationRefusedException("Accept the current developer agreement first.");
                }

                var reasons = new List<string>();
                var emailDomain = EmailDomains.DomainOf(user.Email)!;
                if (EmailDomains.IsDisposable(emailDomain, options.CurrentValue.DisposableEmailDomains))
                {
                    reasons.Add(ReviewReasons.DisposableEmail);
                }
                else if (EmailDomains.MismatchesSite(emailDomain, application.Site))
                {
                    reasons.Add(ReviewReasons.EmailDomainMismatch);
                }

                var now = time.GetUtcNow();
                application.Submit(reasons, now);
                await AppendAsync(application, nameof(ApplicationStatus.Open), application.Status == ApplicationStatus.InReview ? "submitted-for-review" : "submitted", accountId.ToString("D"), string.Join(',', reasons), ct).ConfigureAwait(false);
                if (application.Status == ApplicationStatus.Open)
                {
                    developerId = await CreateDeveloperAsync(application, Automatic, null, ct).ConfigureAwait(false);
                }
                else
                {
                    LogReview(logger, application.Id, string.Join(',', reasons));
                }
            },
            cancellationToken).ConfigureAwait(false);
        return developerId;
    }

    /// <summary>The review queue: applications waiting for an operator, oldest first (#80 builds the operator pages).</summary>
    public Task<List<DeveloperApplication>> ReviewQueueAsync(CancellationToken cancellationToken = default) =>
        db.Set<DeveloperApplication>().AsNoTracking()
            .Where(a => a.Status == ApplicationStatus.InReview)
            .OrderBy(a => a.SubmittedAt)
            .ToListAsync(cancellationToken);

    public async Task<Guid> ApproveAsync(Guid applicationId, string operatorId, string? note, CancellationToken cancellationToken = default)
    {
        Guid developerId = default;
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var application = await db.Set<DeveloperApplication>().SingleOrDefaultAsync(a => a.Id == applicationId, ct).ConfigureAwait(false);
                if (application is not { Status: ApplicationStatus.InReview })
                {
                    throw new ApplicationRefusedException("Only an application in review can be approved.");
                }

                developerId = await CreateDeveloperAsync(application, operatorId, note, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        return developerId;
    }

    public Task RejectAsync(Guid applicationId, string operatorId, string note, CancellationToken cancellationToken = default) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var application = await db.Set<DeveloperApplication>().SingleOrDefaultAsync(a => a.Id == applicationId, ct).ConfigureAwait(false);
                if (application is not { Status: ApplicationStatus.InReview })
                {
                    throw new ApplicationRefusedException("Only an application in review can be rejected.");
                }

                if (string.IsNullOrWhiteSpace(note))
                {
                    throw new ApplicationRefusedException("Give a reason: the applicant sees it.");
                }

                application.Reject(operatorId, note, time.GetUtcNow());
                await AppendAsync(application, nameof(ApplicationStatus.InReview), nameof(ApplicationStatus.Rejected), operatorId, note, ct).ConfigureAwait(false);
            },
            cancellationToken);

    private async Task<Guid> CreateDeveloperAsync(DeveloperApplication application, string decidedBy, string? note, CancellationToken ct)
    {
        if (await db.Developers.AnyAsync(d => d.Slug == application.Slug, ct).ConfigureAwait(false))
        {
            throw new ApplicationRefusedException("That storefront address was taken in the meantime. Choose another and submit again.");
        }

        var now = time.GetUtcNow();
        var previous = application.Status.ToString();
        var developer = new Developer(Guid.NewGuid(), application.AccountId, application.Slug, application.DisplayName, now);
        db.Developers.Add(developer);
        db.Storefronts.Add(new Storefront(developer.Id, now));
        application.Approve(developer.Id, decidedBy, note, now);
        await AppendAsync(application, previous, nameof(ApplicationStatus.Approved), decidedBy, note ?? developer.Id.ToString("D"), ct).ConfigureAwait(false);
        LogApproved(logger, application.Id, developer.Id, decidedBy);
        return developer.Id;
    }

    private Task<DeveloperApplication?> LiveAsync(Guid accountId, CancellationToken ct) =>
        db.Set<DeveloperApplication>()
            .Where(a => a.AccountId == accountId && (a.Status == ApplicationStatus.Open || a.Status == ApplicationStatus.InReview))
            .SingleOrDefaultAsync(ct);

    private Task<LedgerEntry> AppendAsync(DeveloperApplication application, string? previous, string next, string actor, string? reason, CancellationToken ct) =>
        ledger.AppendAsync(new LedgerEntry
        {
            OccurredAt = time.GetUtcNow(),
            EntryType = EntryType,
            SubjectType = SubjectType,
            SubjectId = application.Id.ToString("D"),
            PreviousState = previous,
            NextState = next,
            Source = "onboarding",
            Actor = actor,
            Reason = reason is { Length: > 0 } ? reason : null,
            CorrelationId = application.Id.ToString("N"),
        }, ct);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Developer application {ApplicationId} needs review: {Reasons}.")]
    private static partial void LogReview(ILogger logger, Guid applicationId, string reasons);

    [LoggerMessage(Level = LogLevel.Information, Message = "Developer application {ApplicationId} approved as developer {DeveloperId} by {DecidedBy}.")]
    private static partial void LogApproved(ILogger logger, Guid applicationId, Guid developerId, string decidedBy);
}

public static class OnboardingServiceCollectionExtensions
{
    /// <summary>Developer applications (#75). Site checks use a hardened client: public addresses only, no redirects.</summary>
    public static IServiceCollection AddFreesideOnboarding(this IServiceCollection services)
    {
        services.AddOptions<OnboardingOptions>().BindConfiguration(OnboardingOptions.SectionName);
        services.AddHttpClient(SiteVerifier.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = Payments.Lnurl.OutboundAddressGuard.Connect(() => false),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
            })
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();
        services.TryAddSingleton<SiteVerifier>();
        services.TryAddScoped<DeveloperApplications>();
        return services;
    }
}
