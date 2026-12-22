using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Tests.Catalog;

/// <summary>Who sees what (#73): held adult titles never, mature only after attestation, closed developers' titles never.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class CatalogVisibilityTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_class_and_state_is_shown_only_where_it_should_be()
    {
        var developer = await SeedDeveloperAsync(DeveloperStatus.Active);
        var general = await SeedTitleAsync(developer, ContentClassification.General, list: true);
        var mature = await SeedTitleAsync(developer, ContentClassification.Mature, list: true);
        var adult = await SeedTitleAsync(developer, ContentClassification.Adult, list: true);
        var draft = await SeedTitleAsync(developer, ContentClassification.General, list: false);
        var paused = await SeedTitleAsync(await SeedDeveloperAsync(DeveloperStatus.Paused), ContentClassification.General, list: true);
        var closed = await SeedTitleAsync(await SeedDeveloperAsync(DeveloperStatus.Closed), ContentClassification.General, list: true);
        Guid[] mine = [general, mature, adult, draft, paused, closed];

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var guest = await CatalogVisibility.Visible(db, ageAttested: false).Where(t => mine.Contains(t.Id)).Select(t => t.Id).ToListAsync(Ct);
        var adultViewer = await CatalogVisibility.Visible(db, ageAttested: true).Where(t => mine.Contains(t.Id)).Select(t => t.Id).ToListAsync(Ct);

        Assert.Equal(new[] { general, paused }.Order(), guest.Order());
        Assert.Equal(new[] { general, mature, paused }.Order(), adultViewer.Order());
        Assert.Equal(TitleStatus.Held, (await db.Titles.SingleAsync(t => t.Id == adult, Ct)).Status);
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(100, 14, null)]
    [InlineData(100, 15, "Alert the operator")]
    [InlineData(1000, 199, "Alert the operator")]
    [InlineData(100, 20, "ready to switch on")]
    [InlineData(100, 25, "before any more adult titles")]
    [InlineData(3, 1, "before any more adult titles")]
    public void The_adult_share_and_its_thresholds(int listed, int adult, string? action)
    {
        var share = AdultShare.Of(listed, adult, held: 2);

        Assert.Equal(listed == 0 ? 0 : adult * 10_000 / listed, share.Bps);
        if (action is null)
        {
            Assert.Null(share.Action);
        }
        else
        {
            Assert.Contains(action, share.Action, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_measurement_counts_listed_and_held_titles()
    {
        await SeedTitleAsync(await SeedDeveloperAsync(DeveloperStatus.Active), ContentClassification.Adult, list: true);
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);

        var share = await CatalogMetrics.AdultShareAsync(db, Ct);

        Assert.True(share.Held >= 1);
        Assert.Equal(0, share.ListedAdult);
        Assert.Equal(0, share.Bps);
    }

    private async Task<Guid> SeedDeveloperAsync(DeveloperStatus status)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = now };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", now);
        if (status == DeveloperStatus.Paused)
        {
            developer.Pause(now);
        }
        else if (status == DeveloperStatus.Closed)
        {
            developer.Close(now);
        }

        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);
        return developer.Id;
    }

    private async Task<Guid> SeedTitleAsync(Guid developer, ContentClassification classification, bool list)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var now = DateTimeOffset.UtcNow;
        var title = new Title(Guid.NewGuid(), developer, "t-" + Guid.NewGuid().ToString("N")[..10], "Title", now);
        title.SetPrice(TitlePrice.Free, now);
        title.Classify(classification, adultTitlesOpen: false, now);
        if (list)
        {
            title.List(adultTitlesOpen: false, now);
        }

        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return title.Id;
    }
}
