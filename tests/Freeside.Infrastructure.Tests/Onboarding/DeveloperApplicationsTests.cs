using System.Net;
using System.Text;
using Freeside.Core.Onboarding;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Ledger;
using Freeside.Infrastructure.Onboarding;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Persistence;
using Freeside.Infrastructure.Tests.Payments;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeside.Infrastructure.Tests.Onboarding;

/// <summary>Developer applications (#75): the checks, site verification, the agreement version, review flags and approval.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class DeveloperApplicationsTests(PostgresFixture postgres) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Sites _sites = new();

    public void Dispose() => _sites.Dispose();

    [Fact]
    public async Task A_clean_application_goes_straight_through_and_creates_the_developer()
    {
        var account = await AccountAsync("ada@neon-studio.example", passkey: true);
        var slug = Slug();
        var app = await With(a => a.SaveAsync(account, slug, "Neon Studio", "https://Neon-Studio.example/", Ct));
        Assert.Equal("neon-studio.example", app.Site);

        Assert.Equal(SiteCheck.Missing, await With(a => a.VerifySiteAsync(account, Ct)));
        _sites.Serve("neon-studio.example", "# Freeside\n" + SiteVerifier.Line(app.SiteToken) + "\n");
        Assert.Equal(SiteCheck.Verified, await With(a => a.VerifySiteAsync(account, Ct)));
        await Refused(() => With(async a => { await a.AcceptAgreementAsync(account, "old-version", Ct); return 0; }));
        await With(async a => { await a.AcceptAgreementAsync(account, DeveloperAgreement.CurrentVersion, Ct); return 0; });

        var developerId = await With(a => a.SubmitAsync(account, Ct));

        Assert.NotNull(developerId);
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var developer = db.Developers.Single(d => d.Id == developerId);
        Assert.Equal((account, slug), (developer.AccountId, developer.Slug));
        Assert.True(db.Storefronts.Any(s => s.DeveloperId == developerId));
        var stored = db.Set<DeveloperApplication>().Single(a => a.Id == app.Id);
        Assert.Equal((ApplicationStatus.Approved, DeveloperApplications.Automatic, DeveloperAgreement.CurrentVersion), (stored.Status, stored.DecidedBy, stored.AgreementVersion));
        var steps = db.LedgerEntries.Where(e => e.SubjectId == app.Id.ToString("D")).OrderBy(e => e.Id).Select(e => e.NextState).ToList();
        Assert.Equal(["started", "site-verified", "agreement-accepted", "submitted", "Approved"], steps);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Submitting_needs_a_confirmed_email_and_a_passkey(bool email, bool passkey)
    {
        var account = await AccountAsync(email ? "ada@neon.example" : null, passkey);
        await ReadyAsync(account, "neon.example");

        var ex = await Refused(() => With(a => a.SubmitAsync(account, Ct)));
        Assert.Contains(email ? "passkey" : "email", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ada@mailinator.com", "studio.example", ReviewReasons.DisposableEmail)]
    [InlineData("ada@other-company.example", "studio.example", ReviewReasons.EmailDomainMismatch)]
    public async Task A_flagged_application_waits_for_review_and_an_operator_decides(string email, string site, string reason)
    {
        var account = await AccountAsync(email, passkey: true);
        var app = await ReadyAsync(account, site);

        Assert.Null(await With(a => a.SubmitAsync(account, Ct)));
        var queued = await With(a => a.ReviewQueueAsync(Ct));
        var mine = Assert.Single(queued, a => a.Id == app.Id);
        Assert.Equal([reason], mine.ReviewReasons);
        await Refused(() => With(a => a.SaveAsync(account, Slug(), "Other", site, Ct)));

        var developerId = await With(a => a.ApproveAsync(app.Id, "operator:alice", "Checked the studio's site.", Ct));
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        Assert.Equal(account, db.Developers.Single(d => d.Id == developerId).AccountId);
    }

    [Fact]
    public async Task A_rejected_applicant_can_apply_again()
    {
        var account = await AccountAsync("ada@mailinator.com", passkey: true);
        var app = await ReadyAsync(account, "studio.example");
        await With(a => a.SubmitAsync(account, Ct));

        await With(async a => { await a.RejectAsync(app.Id, "operator:alice", "Disposable email; use a real one.", Ct); return 0; });
        var again = await With(a => a.SaveAsync(account, Slug(), "Studio", "studio.example", Ct));

        Assert.NotEqual(app.Id, again.Id);
        Assert.Equal(ApplicationStatus.Open, again.Status);
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("localhost")]
    [InlineData("freesidegames.com")]
    [InlineData("shop.freesidegames.com")]
    [InlineData("studio.example/path")]
    [InlineData("studio.example:8443")]
    public async Task Hosts_that_cant_hold_a_pin_are_refused(string site)
    {
        var account = await AccountAsync("ada@studio.example", passkey: true);
        await Refused(() => With(a => a.SaveAsync(account, Slug(), "Studio", site, Ct)));
    }

    [Fact]
    public async Task A_storefront_address_in_use_is_refused_and_changing_the_site_needs_a_new_check()
    {
        var first = await AccountAsync("a@one.example", passkey: true);
        var second = await AccountAsync("b@two.example", passkey: true);
        var slug = Slug();
        var app = await ReadyAsync(first, "one.example", slug);
        await Refused(() => With(a => a.SaveAsync(second, slug, "Copycat", "two.example", Ct)));

        var moved = await With(a => a.SaveAsync(first, slug, "Studio", "new-one.example", Ct));

        Assert.Null(moved.SiteVerifiedAt);
        Assert.NotEqual(app.SiteToken, moved.SiteToken);
    }

    private async Task<DeveloperApplication> ReadyAsync(Guid account, string site, string? slug = null)
    {
        var app = await With(a => a.SaveAsync(account, slug ?? Slug(), "Studio", site, Ct));
        _sites.Serve(app.Site, SiteVerifier.Line(app.SiteToken));
        await With(a => a.VerifySiteAsync(account, Ct));
        await With(async a => { await a.AcceptAgreementAsync(account, DeveloperAgreement.CurrentVersion, Ct); return 0; });
        return app;
    }

    private static string Slug() => "dev-" + Guid.NewGuid().ToString("N")[..12];

    private static async Task<ApplicationRefusedException> Refused(Func<Task> act) => await Assert.ThrowsAsync<ApplicationRefusedException>(act);

    private async Task<Guid> AccountAsync(string? email, bool passkey)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var user = new FreesideUser
        {
            Id = Guid.NewGuid(),
            UserName = Guid.NewGuid().ToString("N"),
            Email = email is null ? null : Guid.NewGuid().ToString("N")[..6] + email,
            EmailConfirmed = email is not null,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Users.Add(user);
        if (passkey)
        {
            db.Set<IdentityUserPasskey<Guid>>().Add(new IdentityUserPasskey<Guid>
            {
                UserId = user.Id,
                CredentialId = Guid.NewGuid().ToByteArray(),
                Data = new IdentityPasskeyData { PublicKey = [1, 2, 3], CreatedAt = DateTimeOffset.UtcNow, Transports = [], AttestationObject = [], ClientDataJson = [], Name = "test" },
            });
        }

        await db.SaveChangesAsync(Ct);
        return user.Id;
    }

    private async Task<T> With<T>(Func<DeveloperApplications, Task<T>> act)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var applications = new DeveloperApplications(
            db, new EfUnitOfWork(db), new EfLedgerWriter(db),
            new SiteVerifier(_sites, NullLogger<SiteVerifier>.Instance),
            new OptionsBox<SignedPayoutOptions>(new SignedPayoutOptions { Host = "freesidegames.com" }),
            new OptionsBox<OnboardingOptions>(new OnboardingOptions()),
            TimeProvider.System, NullLogger<DeveloperApplications>.Instance);
        return await act(applications);
    }

    /// <summary>Applicants' sites: each host's verification file.</summary>
    private sealed class Sites : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

        public void Serve(string host, string body)
        {
            lock (_files)
            {
                _files[host] = body;
            }
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            string? body;
            lock (_files)
            {
                _files.TryGetValue(uri.Host, out body);
            }

            return Task.FromResult(uri.Scheme == "https" && uri.AbsolutePath == SiteVerifier.WellKnownPath && body is not null
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/plain") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
