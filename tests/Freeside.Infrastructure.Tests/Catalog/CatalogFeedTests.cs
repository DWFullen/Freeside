using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Tests.Catalog;

/// <summary>The main feeds (#71): order, pages, tags, and what never shows. Each test uses its own tag, since the database is shared.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class CatalogFeedTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset _t0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task New_releases_are_newest_first_and_paged()
    {
        var tag = NewTag();
        var developer = await SeedDeveloperAsync(DeveloperStatus.Active);
        var names = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            names.Add(await SeedTitleAsync(developer, tag, listedAt: _t0.AddDays(i)));
        }

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var feed = new CatalogFeed(db);
        var first = await feed.GetAsync(FeedOrder.NewReleases, ageAttested: false, tag, page: 1, pageSize: 2, cancellationToken: Ct);
        var second = await feed.GetAsync(FeedOrder.NewReleases, ageAttested: false, tag, page: 2, pageSize: 2, cancellationToken: Ct);
        var last = await feed.GetAsync(FeedOrder.NewReleases, ageAttested: false, tag, page: 3, pageSize: 2, cancellationToken: Ct);

        Assert.Equal([names[4], names[3]], first.Items.Select(i => i.Name));
        Assert.Equal([names[2], names[1]], second.Items.Select(i => i.Name));
        Assert.Equal([names[0]], last.Items.Select(i => i.Name));
        Assert.True(first.HasNext);
        Assert.False(last.HasNext);
        Assert.Contains(tag, first.Items[0].Tags);
    }

    [Fact]
    public async Task Updated_lists_only_titles_with_a_build_after_listing_newest_build_first()
    {
        var tag = NewTag();
        var developer = await SeedDeveloperAsync(DeveloperStatus.Active);
        var neverUpdated = await SeedTitleAsync(developer, tag, listedAt: _t0, buildAt: _t0.AddHours(-1));
        var older = await SeedTitleAsync(developer, tag, listedAt: _t0, buildAt: _t0.AddDays(2));
        var newer = await SeedTitleAsync(developer, tag, listedAt: _t0.AddDays(1), buildAt: _t0.AddDays(3));

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var page = await new CatalogFeed(db).GetAsync(FeedOrder.Updated, ageAttested: false, tag, cancellationToken: Ct);

        Assert.Equal([newer, older], page.Items.Select(i => i.Name));
        Assert.DoesNotContain(neverUpdated, page.Items.Select(i => i.Name));
        Assert.Equal(_t0.AddDays(3), page.Items[0].At);
    }

    [Fact]
    public async Task Delisted_paused_held_closed_and_unconfirmed_mature_titles_are_handled()
    {
        var tag = NewTag();
        var active = await SeedDeveloperAsync(DeveloperStatus.Active);
        var shown = await SeedTitleAsync(active, tag, listedAt: _t0);
        var onPaused = await SeedTitleAsync(await SeedDeveloperAsync(DeveloperStatus.Paused), tag, listedAt: _t0);
        await SeedTitleAsync(await SeedDeveloperAsync(DeveloperStatus.Closed), tag, listedAt: _t0);
        await SeedTitleAsync(active, tag, listedAt: _t0, change: t => t.Delist(_t0));
        await SeedTitleAsync(active, tag, listedAt: _t0, classification: ContentClassification.Adult);
        var mature = await SeedTitleAsync(active, tag, listedAt: _t0, classification: ContentClassification.Mature);

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var feed = new CatalogFeed(db);
        var guest = await feed.GetAsync(FeedOrder.NewReleases, ageAttested: false, tag, cancellationToken: Ct);
        var adult = await feed.GetAsync(FeedOrder.NewReleases, ageAttested: true, tag, cancellationToken: Ct);

        // A paused storefront keeps its titles visible (#69); buying is what's off.
        Assert.Equal(new[] { shown, onPaused }.Order(), guest.Items.Select(i => i.Name).Order());
        Assert.Equal(new[] { shown, onPaused, mature }.Order(), adult.Items.Select(i => i.Name).Order());
    }

    [Fact]
    public async Task A_tag_that_cant_exist_matches_nothing_and_the_tag_filter_uses_the_index()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var feed = new CatalogFeed(db);

        Assert.Empty((await feed.GetAsync(FeedOrder.NewReleases, ageAttested: true, "'; DROP TABLE titles; --", cancellationToken: Ct)).Items);
        var sql = db.Titles.Where(t => EF.Property<string[]>(t, "_tags").Contains("x")).ToQueryString();
        Assert.Contains("@>", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Tags_are_normalised_and_limited()
    {
        var title = new Title(Guid.NewGuid(), Guid.NewGuid(), "a-title", "A", _t0);
        title.SetTags([" Roguelike", "pixel art", "roguelike"], _t0);

        Assert.Equal(["pixel art", "roguelike"], title.Tags);
        Assert.Throws<ArgumentException>(() => title.SetTags(["<script>"], _t0));
        Assert.Throws<ArgumentException>(() => title.SetTags(Enumerable.Range(0, Title.MaxTags + 1).Select(i => "t" + i), _t0));
        title.RecordBuild(_t0.AddDays(2));
        title.RecordBuild(_t0.AddDays(1));
        Assert.Equal(_t0.AddDays(2), title.LatestBuildAt);
    }

    private static string NewTag() => "t" + Guid.NewGuid().ToString("N")[..12];

    private async Task<Guid> SeedDeveloperAsync(DeveloperStatus status)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = _t0 };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], "Studio", _t0);
        if (status == DeveloperStatus.Paused)
        {
            developer.Pause(_t0);
        }
        else if (status == DeveloperStatus.Closed)
        {
            developer.Close(_t0);
        }

        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);
        return developer.Id;
    }

    private async Task<string> SeedTitleAsync(Guid developer, string tag, DateTimeOffset listedAt, DateTimeOffset? buildAt = null, ContentClassification classification = ContentClassification.General, Action<Title>? change = null)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var name = "Feed " + Guid.NewGuid().ToString("N")[..10];
        var title = new Title(Guid.NewGuid(), developer, "f-" + Guid.NewGuid().ToString("N")[..10], name, listedAt);
        title.SetPrice(TitlePrice.Free, listedAt);
        title.SetTags([tag], listedAt);
        title.Classify(classification, adultTitlesOpen: false, listedAt);
        title.List(adultTitlesOpen: false, listedAt);
        if (buildAt is { } at)
        {
            title.RecordBuild(at);
        }

        change?.Invoke(title);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return name;
    }
}
