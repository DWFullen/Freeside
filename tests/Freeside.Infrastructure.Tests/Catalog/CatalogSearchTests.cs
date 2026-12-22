using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;

namespace Freeside.Infrastructure.Tests.Catalog;

/// <summary>Postgres full-text search (#72). Each test searches for its own made-up word, since the database is shared.</summary>
[Collection(nameof(PostgresDatabase))]
public sealed class CatalogSearchTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset _t0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_match_in_the_name_ranks_above_one_in_the_description_and_tags_and_developers_match()
    {
        var word = Word();
        var developer = await SeedDeveloperAsync("Studio " + word);
        var other = await SeedDeveloperAsync("Plain Studio");
        var inDescription = await SeedTitleAsync(other, "Quiet Game", description: $"Somewhere in it there is a {word}.");
        var inName = await SeedTitleAsync(other, $"The {word} Returns");
        var inTag = await SeedTitleAsync(other, "Tagged Game", tags: [word]);
        var byDeveloper = await SeedTitleAsync(developer, "Developer Game");

        var names = (await SearchAsync(word)).Items.Select(i => i.Name).ToList();

        Assert.Equal(inName, names[0]);
        Assert.Equal(new[] { inDescription, inName, inTag, byDeveloper }.Order(), names.Order());
        Assert.True(names.IndexOf(inTag) < names.IndexOf(inDescription));
    }

    [Fact]
    public async Task Stemming_and_web_search_syntax_work()
    {
        var word = Word();
        var other = await SeedDeveloperAsync("Plain Studio");
        var running = await SeedTitleAsync(other, $"Running {word}");
        var flying = await SeedTitleAsync(other, $"Flying {word}");

        Assert.Equal([running], (await SearchAsync($"run {word}")).Items.Select(i => i.Name));
        Assert.Equal([flying], (await SearchAsync($"{word} -running")).Items.Select(i => i.Name));
        Assert.Equal(new[] { running, flying }.Order(), (await SearchAsync($"\"running {word}\" or \"flying {word}\"")).Items.Select(i => i.Name).Order());
    }

    [Fact]
    public async Task Search_follows_the_feed_visibility_rules()
    {
        var word = Word();
        var developer = await SeedDeveloperAsync("Plain Studio");
        var shown = await SeedTitleAsync(developer, $"{word} One");
        await SeedTitleAsync(developer, $"{word} Delisted", change: t => t.Delist(_t0));
        await SeedTitleAsync(developer, $"{word} Adult", classification: ContentClassification.Adult);
        var mature = await SeedTitleAsync(developer, $"{word} Mature", classification: ContentClassification.Mature);

        Assert.Equal([shown], (await SearchAsync(word)).Items.Select(i => i.Name));
        Assert.Equal(new[] { shown, mature }.Order(), (await SearchAsync(word, ageAttested: true)).Items.Select(i => i.Name).Order());
    }

    [Theory]
    [InlineData("'; DROP TABLE titles; --")]
    [InlineData("a & b | !c <-> d:*")]
    [InlineData("((((")]
    [InlineData("\"")]
    [InlineData("\0\u0001 ")]
    [InlineData("-")]
    public async Task Hostile_or_odd_input_is_just_text(string query)
    {
        var page = await SearchAsync(query);

        Assert.NotNull(page);
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        Assert.True(db.Titles.Any());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("  space   game\t", "space game")]
    [InlineData("a\u0000b", "ab")]
    public void Queries_are_normalised(string? input, string? expected) =>
        Assert.Equal(expected, CatalogSearch.Normalize(input));

    [Fact]
    public void Long_queries_are_cut() =>
        Assert.Equal(CatalogSearch.MaxQueryLength, CatalogSearch.Normalize(new string('a', 500))!.Length);

    private async Task<FeedPage> SearchAsync(string query, bool ageAttested = false)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        return await new CatalogSearch(db).SearchAsync(query, ageAttested, cancellationToken: Ct);
    }

    // A word no other test or English text will contain, which the English stemmer leaves alone.
    private static string Word() => "zq" + string.Concat(Guid.NewGuid().ToString("N")[..10].Select(c => (char)('a' + (c % 20))));

    private async Task<Guid> SeedDeveloperAsync(string name)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = _t0 };
        var developer = new Developer(Guid.NewGuid(), user.Id, "dev-" + Guid.NewGuid().ToString("N")[..12], name, _t0);
        db.Users.Add(user);
        db.Developers.Add(developer);
        await db.SaveChangesAsync(Ct);
        return developer.Id;
    }

    private async Task<string> SeedTitleAsync(Guid developer, string name, string? description = null, string[]? tags = null, ContentClassification classification = ContentClassification.General, Action<Title>? change = null)
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var title = new Title(Guid.NewGuid(), developer, "s-" + Guid.NewGuid().ToString("N")[..10], name, _t0);
        title.UpdateStorePage(name, null, description, null, [], _t0);
        title.SetTags(tags ?? [], _t0);
        title.SetPrice(TitlePrice.Free, _t0);
        title.Classify(classification, adultTitlesOpen: false, _t0);
        title.List(adultTitlesOpen: false, _t0);
        change?.Invoke(title);
        db.Titles.Add(title);
        await db.SaveChangesAsync(Ct);
        return name;
    }
}
