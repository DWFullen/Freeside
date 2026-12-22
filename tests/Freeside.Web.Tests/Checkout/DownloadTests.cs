using System.Net;
using System.Net.Http.Headers;
using Freeside.Core.Artifacts;
using Freeside.Core.Catalog;
using Freeside.Core.Payments;
using Freeside.Core.Payments.Fakes;
using Freeside.Infrastructure.Artifacts;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Security;
using Freeside.Web.Tests.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Freeside.Web.Tests.Checkout;

/// <summary>
/// Downloads (#101; AGENTS.md §5.2): only an active entitlement gets a URL, the URL is for one
/// file and expires in minutes, it serves Range requests, every URL is logged, and an
/// entitlement gets a limited number an hour.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class DownloadTests(AuthServices services) : IDisposable
{
    private static readonly Uri _library = new("/library", UriKind.Relative);

    private readonly string _root = Directory.CreateTempSubdirectory("freeside-artifacts-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Dictionary<string, string?> Settings(int perHour = 30) => new()
    {
        ["Payments:Strike:Adapter"] = "Fake",
        ["Payments:RateAdapter"] = "Fake",
        ["Payments:PayoutPlanAdapter"] = "Fake",
        ["Artifacts:Adapter"] = "Fake",
        ["Artifacts:FakeRoot"] = _root,
        ["Artifacts:DownloadsPerHour"] = perHour.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    [Fact]
    public async Task An_owner_gets_the_file_as_an_attachment_and_can_resume_it_with_a_range()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (build, content) = await OwnedBuildAsync(factory, client);
        var bytes = new System.Collections.Concurrent.ConcurrentQueue<long>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == Infrastructure.Observability.PaymentMetrics.MeterName
                && instrument.Name == Infrastructure.Observability.PaymentMetrics.DownloadBytesName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => bytes.Enqueue(value));
        listener.Start();

        var url = await DownloadUrlAsync(client, build);
        Assert.Contains((long)content.Length, bytes); // the egress estimate (#121)
        Assert.StartsWith(FakeArtifactStore.PathPrefix, url.OriginalString, StringComparison.Ordinal);

        using var whole = await client.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(content, await whole.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("attachment", whole.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("game-1.0.0.tar.gz", whole.Content.Headers.ContentDisposition?.FileNameStar);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(1000, 1999);
        using var part = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(content[1000..2000], await part.Content.ReadAsByteArrayAsync(Ct));

        Assert.Equal(1, await DownloadCountAsync(build));
    }

    [Fact]
    public async Task Someone_who_does_not_own_the_title_gets_no_url()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var buyer = factory.CreateClient();
        await SignedIn.AccountAsync(services, buyer);
        var (build, _) = await OwnedBuildAsync(factory, buyer);

        using var other = factory.CreateClient();
        await SignedIn.AccountAsync(services, other);
        using var response = await PostDownloadAsync(other, build);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal(0, await DownloadCountAsync(build));
    }

    [Fact]
    public async Task A_frozen_copy_is_refused_and_a_revoked_one_is_not_owned()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (build, _) = await OwnedBuildAsync(factory, client);

        await SetEntitlementAsync(build, "Frozen");
        using (var frozen = await PostDownloadAsync(client, build))
        {
            Assert.Equal(HttpStatusCode.Forbidden, frozen.StatusCode);
            Assert.Null(frozen.Headers.Location);
        }

        await SetEntitlementAsync(build, "Revoked");
        using var revoked = await PostDownloadAsync(client, build);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.Equal(0, await DownloadCountAsync(build));
    }

    [Fact]
    public async Task A_guest_downloads_with_their_claim_code()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var client = factory.CreateClient();
        var (build, content) = await OwnedBuildAsync(factory, client);

        var url = await DownloadUrlAsync(client, build);

        Assert.Equal(content, await client.GetByteArrayAsync(url, Ct));
    }

    [Fact]
    public async Task An_entitlement_gets_a_limited_number_of_urls_an_hour()
    {
        await using var factory = new AuthWebFactory(services, Settings(perHour: 2));
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (build, _) = await OwnedBuildAsync(factory, client);

        await DownloadUrlAsync(client, build);
        await DownloadUrlAsync(client, build);
        using var third = await PostDownloadAsync(client, build);

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal(2, await DownloadCountAsync(build));
    }

    [Fact]
    public async Task An_expired_or_altered_url_serves_nothing()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<FakeArtifactStore>();
        var sha = await store.AddAsync([1, 2, 3], Ct);

        var expired = await store.GetDownloadUrlAsync(new ArtifactRef(sha, "a.bin"), TimeSpan.FromMilliseconds(1), Ct);
        await Task.Delay(50, Ct);
        using (var response = await client.GetAsync(expired, Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        var fresh = await store.GetDownloadUrlAsync(new ArtifactRef(sha, "a.bin"), TimeSpan.FromMinutes(1), Ct);
        using var altered = await client.GetAsync(new Uri(fresh.OriginalString[..^2] + "xx", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, altered.StatusCode);
    }

    [Fact]
    public async Task The_download_log_is_insert_only()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (build, _) = await OwnedBuildAsync(factory, client);
        await DownloadUrlAsync(client, build);

        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            PostgresFixture.ExecuteAsync(services.AppConnectionString, "UPDATE downloads SET created_at = now() WHERE build_id = @build", ("build", build)));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, update.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            PostgresFixture.ExecuteAsync(services.Postgres.SuperuserConnectionString, "DELETE FROM downloads WHERE build_id = @build", ("build", build)));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, delete.SqlState);
    }

    [Fact]
    public void The_library_page_lets_its_forms_redirect_to_the_artifact_store_and_nowhere_else()
    {
        var policy = SecurityHeaders.ContentSecurityPolicyAllowingFormRedirectTo(new Uri("https://acct.r2.cloudflarestorage.com/some/path"));

        Assert.Contains("form-action 'self' https://acct.r2.cloudflarestorage.com;", policy, StringComparison.Ordinal);
        Assert.Equal(SecurityHeaders.ContentSecurityPolicy, SecurityHeaders.ContentSecurityPolicyAllowingFormRedirectTo(null));
    }

    /// <summary>Buys a new title (as a guest, the claim code is opened in this client) with one real artifact.</summary>
    [Fact]
    public async Task The_checksum_and_signed_manifest_are_published_next_to_the_build()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (build, content) = await OwnedBuildAsync(factory, client, manifestJson: "{\"kind\":8812}");
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));

        var library = await client.GetStringAsync(_library, Ct);
        Assert.Contains($"/builds/{build}/SHA256SUMS", library, StringComparison.Ordinal);
        Assert.Contains($"/builds/{build}/manifest.json", library, StringComparison.Ordinal);

        using var anonymous = factory.CreateClient();
        using var sums = await anonymous.GetAsync(new Uri($"/builds/{build}/SHA256SUMS", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, sums.StatusCode);
        Assert.Equal($"{sha} *game-1.0.0.tar.gz\n", await sums.Content.ReadAsStringAsync(Ct));
        Assert.Contains("immutable", sums.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal("{\"kind\":8812}", await anonymous.GetStringAsync(new Uri($"/builds/{build}/manifest.json", UriKind.Relative), Ct));

        using var missing = await anonymous.GetAsync(new Uri($"/builds/{Guid.NewGuid()}/SHA256SUMS", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private async Task<(Guid Build, byte[] Content)> OwnedBuildAsync(AuthWebFactory factory, HttpClient client, string? manifestJson = null)
    {
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, title.StartPage);
        using (var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UsState"] = "TX",
            ["Zip"] = "78701",
            ["__RequestVerificationToken"] = token,
        }))
        using (var started = await client.PostAsync(title.StartPage, form, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        }

        var pay = await client.GetStringAsync(new Uri("/checkout/pay", UriKind.Relative), Ct);
        var invoice = await CheckoutSeed.LatestInvoiceAsync(services.AppConnectionString, title.DeveloperId);
        factory.Services.GetServices<IPaymentRail>().OfType<FakeStrikeRail>().Single().Settle(invoice);
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PaymentService>().RefreshAsync(invoice, "test", null, Ct);
        }

        if (System.Text.RegularExpressions.Regex.Match(pay, "<code>([A-Za-z0-9_-]{43})</code>") is { Success: true } code)
        {
            using var claimed = await PostAsync(client, "Claim", ("ClaimCode", code.Groups[1].Value));
            Assert.Equal(HttpStatusCode.Redirect, claimed.StatusCode);
        }

        var content = System.Security.Cryptography.RandomNumberGenerator.GetBytes(64 * 1024);
        var sha = await factory.Services.GetRequiredService<FakeArtifactStore>().AddAsync(content, Ct);
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        var build = await CheckoutSeed.AddBuildAsync(services.AppConnectionString, titleId, "1.0.0", sha, content.Length, "game-1.0.0.tar.gz", manifestJson);
        return (build, content);
    }

    private static async Task<Uri> DownloadUrlAsync(HttpClient client, Guid build)
    {
        using var response = await PostDownloadAsync(client, build);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!;
    }

    private static Task<HttpResponseMessage> PostDownloadAsync(HttpClient client, Guid build) =>
        PostAsync(client, $"Download&build={build}");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, params (string Name, string Value)[] fields)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, _library);
        using var form = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)).Append(KeyValuePair.Create("__RequestVerificationToken", token)));
        return await client.PostAsync(new Uri($"/library?handler={handler}", UriKind.Relative), form, Ct);
    }

    private async Task SetEntitlementAsync(Guid build, string status) =>
        await PostgresFixture.ExecuteAsync(services.Postgres.SuperuserConnectionString,
            "UPDATE entitlements SET status = @status FROM builds WHERE builds.title_id = entitlements.title_id AND builds.id = @build",
            ("status", status), ("build", build));

    [Fact]
    public async Task One_correlation_ID_runs_from_the_order_through_payment_and_entitlement_to_the_download()
    {
        await using var factory = new AuthWebFactory(services, Settings());
        using var client = factory.CreateClient();
        await SignedIn.AccountAsync(services, client);
        var (build, _) = await OwnedBuildAsync(factory, client);
        await DownloadUrlAsync(client, build);

        var connection = services.Postgres.SuperuserConnectionString;
        var downloadCorrelation = await PostgresFixture.ScalarAsync<string>(connection, $"SELECT correlation_id FROM downloads WHERE build_id = '{build}'");
        var entitlement = await PostgresFixture.ScalarAsync<Guid>(connection, $"SELECT entitlement_id FROM downloads WHERE build_id = '{build}'");
        var orderCorrelation = await PostgresFixture.ScalarAsync<string>(connection,
            $"SELECT o.correlation_id FROM orders o JOIN entitlements e ON e.order_id = o.id WHERE e.id = '{entitlement}'");
        var ledgerCorrelations = await PostgresFixture.ScalarAsync<long>(connection, $"""
            SELECT count(DISTINCT correlation_id) FROM ledger_entries
            WHERE correlation_id = '{orderCorrelation}' AND subject_type IN ('rail-invoice', 'order', 'entitlement')
            """);
        var kinds = await PostgresFixture.ScalarAsync<long>(connection,
            $"SELECT count(DISTINCT subject_type) FROM ledger_entries WHERE correlation_id = '{orderCorrelation}' AND subject_type IN ('rail-invoice', 'entitlement')");

        Assert.StartsWith("checkout-", orderCorrelation, StringComparison.Ordinal);
        Assert.Equal(orderCorrelation, downloadCorrelation);
        Assert.Equal(1, ledgerCorrelations);
        Assert.Equal(2, kinds);
    }

    private Task<long> DownloadCountAsync(Guid build) =>
        PostgresFixture.ScalarAsync<long>(services.Postgres.SuperuserConnectionString, $"SELECT count(*) FROM downloads WHERE build_id = '{build}'");
}
