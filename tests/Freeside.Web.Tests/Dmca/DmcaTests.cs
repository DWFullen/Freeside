using System.Net;
using Freeside.Core.Catalog;
using Freeside.Infrastructure.Dmca;
using Freeside.Infrastructure.Fees;
using Freeside.Infrastructure.Operations;
using Freeside.Infrastructure.Tests;
using Freeside.Web.Tests.Accounts;
using Freeside.Web.Tests.Checkout;
using Microsoft.Extensions.DependencyInjection;

namespace Freeside.Web.Tests.Dmca;

/// <summary>
/// The DMCA workflow (#128): notice, operator check, takedown from new sales, counter-notice,
/// reinstatement after the waiting period, and the repeat-infringer pause. Owners keep their files.
/// </summary>
[Collection(nameof(AuthServicesGroup))]
public sealed class DmcaTests(AuthServices services)
{
    private static readonly Uri _form = new("/dmca", UriKind.Relative);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_public_form_needs_every_statutory_element()
    {
        await using var factory = new AuthWebFactory(services);
        using var client = factory.CreateClient();
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));

        using (var missing = await SubmitAsync(client, title, perjury: false))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Contains("penalty of perjury", WebUtility.HtmlDecode(await missing.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }

        using (var sent = await SubmitAsync(client, title, perjury: true))
        {
            Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
            Assert.Contains("data-testid=\"sent\"", await sent.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // Received only: nothing comes down until an operator checks it.
        Assert.Equal("Received", await PostgresFixture.ScalarAsync<string>(services.AppConnectionString, $"SELECT status FROM dmca_notices WHERE developer_id = '{title.DeveloperId}'"));
        Assert.Equal("Listed", await TitleStatusAsync(title));
    }

    [Fact]
    public async Task An_upheld_notice_comes_down_and_a_counter_notice_brings_it_back_after_the_wait()
    {
        var clock = new ManualClock(new DateTimeOffset(2027, 1, 4, 12, 0, 0, TimeSpan.Zero)); // a Monday
        await using var factory = new AuthWebFactory(services) { Clock = clock };
        var title = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        using var scope = factory.Services.CreateScope();
        var notices = scope.ServiceProvider.GetRequiredService<DmcaNotices>();
        var reviews = scope.ServiceProvider.GetRequiredService<OperatorReviews>();
        var id = await notices.SubmitAsync(Input(title), Ct);

        var item = Assert.Single(await reviews.ListAsync(Ct), i => i.Kind == ReviewKind.Dmca && i.Key == id.ToString("D"));
        Assert.Contains(ReviewAction.Accept, item.Actions);
        await reviews.ResolveAsync(ReviewKind.Dmca, item.Key, ReviewAction.Accept, "operator:test", "all elements present", Ct);

        Assert.Equal("Delisted", await TitleStatusAsync(title));
        var titleId = await CheckoutSeed.TitleIdAsync(services.AppConnectionString, title);
        var relist = await Assert.ThrowsAsync<ListingRefusedException>(() => scope.ServiceProvider.GetRequiredService<TitleListing>().ListAsync(title.DeveloperId, titleId, "account:dev", "c", ownershipAttested: true, Ct));
        Assert.Contains("DMCA", relist.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<DmcaRefusedException>(() => notices.CounterAsync(Guid.NewGuid(), id, Counter(), Ct));
        var after = await notices.CounterAsync(title.DeveloperId, id, Counter(), Ct);
        Assert.Equal(new DateTimeOffset(2027, 1, 19, 12, 0, 0, TimeSpan.Zero), after); // 11 business days

        Assert.Equal(0, await notices.ReinstateDueAsync(Ct));
        clock.Advance(after - clock.GetUtcNow());
        Assert.Equal(1, await notices.ReinstateDueAsync(Ct));

        Assert.Equal("Reinstated", await PostgresFixture.ScalarAsync<string>(services.AppConnectionString, $"SELECT status FROM dmca_notices WHERE id = '{id}'"));
        Assert.Equal("Listed", await TitleStatusAsync(title));
        Assert.Equal(4L, await PostgresFixture.ScalarAsync<long>(services.AppConnectionString, $"SELECT count(*) FROM ledger_entries WHERE subject_type = 'dmca-notice' AND subject_id = '{id}'"));
    }

    [Fact]
    public async Task Three_notices_that_hold_in_a_year_pause_the_developer_for_review()
    {
        await using var factory = new AuthWebFactory(services);
        var first = await CheckoutSeed.ListedTitleAsync(services.AppConnectionString, PriceAmount.Usd(500));
        using var scope = factory.Services.CreateScope();
        var notices = scope.ServiceProvider.GetRequiredService<DmcaNotices>();
        for (var i = 0; i < DmcaNotices.RepeatThreshold; i++)
        {
            var id = await notices.SubmitAsync(Input(first), Ct);
            await notices.UpholdAsync(id, "operator:test", "complete", Ct);
        }

        var open = await scope.ServiceProvider.GetRequiredService<SalesPauses>().OpenAsync(first.DeveloperId, Ct);
        Assert.Contains(PauseReasons.RepeatInfringer, open);
        Assert.Contains(await scope.ServiceProvider.GetRequiredService<OperatorReviews>().ListAsync(Ct), i => i.Kind == ReviewKind.SalesPause && i.Key == $"{first.DeveloperId:D}:{PauseReasons.RepeatInfringer}");
    }

    [Theory]
    [InlineData("2027-01-08", 1, "2027-01-11")] // Friday + 1 = Monday
    [InlineData("2027-01-04", 5, "2027-01-11")]
    [InlineData("2027-01-09", 1, "2027-01-11")] // Saturday + 1 = Monday
    public void Business_days_skip_weekends(string from, int days, string expected) =>
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), DateOnly.FromDateTime(DmcaNotices.AddBusinessDays(DateTimeOffset.Parse(from, System.Globalization.CultureInfo.InvariantCulture), days).UtcDateTime));

    private static DmcaNoticeInput Input(CheckoutSeed.SeededTitle title) =>
        new(title.Slug, title.DeveloperSlug, "Rights Holder", "rights@example.com", "1 Main St, Springfield", "My game, Star Drift", "The whole game", true, true, "Rights Holder");

    private static DmcaCounterInput Counter() =>
        new("Dev Person", "2 Side St, Shelbyville, 555-0100", "The whole title, at its store page", true, true, "Dev Person");

    private Task<string> TitleStatusAsync(CheckoutSeed.SeededTitle title) => PostgresFixture.ScalarAsync<string>(
        services.AppConnectionString, $"SELECT status FROM titles WHERE developer_id = '{title.DeveloperId}' AND slug = '{title.Slug}'");

    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient client, CheckoutSeed.SeededTitle title, bool perjury)
    {
        var token = await LoginLinkTests.AntiforgeryTokenAsync(client, _form);
        var fields = new Dictionary<string, string>
        {
            ["Notice.StorePage"] = $"https://freesidegames.com/{title.DeveloperSlug}/{title.Slug}",
            ["Notice.Work"] = "My game",
            ["Notice.Material"] = "The whole game",
            ["Notice.Name"] = "Rights Holder",
            ["Notice.Email"] = "rights@example.com",
            ["Notice.Contact"] = "1 Main St",
            ["Notice.GoodFaith"] = "true",
            ["Notice.Signature"] = "Rights Holder",
            ["__RequestVerificationToken"] = token,
        };
        if (perjury)
        {
            fields["Notice.Accurate"] = "true";
        }

        using var form = new FormUrlEncodedContent(fields);
        return await client.PostAsync(_form, form, Ct);
    }
}
