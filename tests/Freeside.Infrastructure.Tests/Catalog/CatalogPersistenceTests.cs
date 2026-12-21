using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Freeside.Infrastructure.Tests.Catalog;

/// <summary>
/// The catalog round-trips through Postgres, and the database keeps what project.md P3 promises:
/// nothing in the catalog can be deleted by the app, and builds can't be changed by anyone.
/// </summary>
[Collection(nameof(PostgresDatabase))]
public sealed class CatalogPersistenceTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Developers_titles_and_builds_round_trip()
    {
        var (developer, title, build) = await SeedAsync();

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var loadedDeveloper = await db.Developers.SingleAsync(d => d.Id == developer.Id, Ct);
        var loadedTitle = await db.Titles.SingleAsync(t => t.Id == title.Id, Ct);
        var loadedBuild = await db.Builds.SingleAsync(b => b.Id == build.Id, Ct);
        var storefront = await db.Storefronts.SingleAsync(s => s.DeveloperId == developer.Id, Ct);

        Assert.Equal((developer.Slug, DeveloperStatus.Active), (loadedDeveloper.Slug, loadedDeveloper.Status));
        Assert.Equal(TitlePrice.PayWhatYouWant(PriceAmount.Usd(300), PriceAmount.Usd(1500)), loadedTitle.Price);
        Assert.Equal(["violence"], loadedTitle.ContentDescriptors);
        Assert.Equal((TitleStatus.Listed, ContentClassification.Mature), (loadedTitle.Status, loadedTitle.Classification));
        Assert.Equal((BuildOs.Linux, "1.0.0", build.ArtifactSha256, 1234L), (loadedBuild.Os, loadedBuild.Version, loadedBuild.ArtifactSha256, loadedBuild.SizeBytes));
        Assert.Equal("#00ff88", storefront.AccentColor);
    }

    [Fact]
    public async Task Developer_slugs_are_unique()
    {
        var (developer, _, _) = await SeedAsync();
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        db.Developers.Add(new Developer(Guid.NewGuid(), await NewAccountAsync(), developer.Slug, "Copycat", _now));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, ((PostgresException)ex.InnerException!).SqlState);
    }

    [Fact]
    public async Task A_build_version_is_published_once_per_os()
    {
        var (_, title, build) = await SeedAsync();
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        db.Builds.Add(new Build(Guid.NewGuid(), title.Id, build.Os, build.Version, new string('b', 64), 99, "other.tar.gz", _now));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, ((PostgresException)ex.InnerException!).SqlState);
    }

    [Fact]
    public async Task Pausing_closing_and_delisting_keep_every_build()
    {
        var (developer, title, build) = await SeedAsync();
        await using (var db = PostgresFixture.CreateContext(postgres.AppConnectionString))
        {
            var d = await db.Developers.SingleAsync(x => x.Id == developer.Id, Ct);
            var t = await db.Titles.SingleAsync(x => x.Id == title.Id, Ct);
            d.Pause(_now);
            d.Close(_now);
            t.Delist(_now);
            await db.SaveChangesAsync(Ct);
        }

        await using var check = PostgresFixture.CreateContext(postgres.AppConnectionString);
        Assert.Equal(DeveloperStatus.Closed, (await check.Developers.SingleAsync(x => x.Id == developer.Id, Ct)).Status);
        Assert.Equal(TitleStatus.Delisted, (await check.Titles.SingleAsync(x => x.Id == title.Id, Ct)).Status);
        Assert.True(await check.Builds.AnyAsync(b => b.Id == build.Id, Ct));
    }

    [Theory]
    [InlineData("DELETE FROM developers WHERE id = @id")]
    [InlineData("DELETE FROM storefronts WHERE developer_id = @id")]
    [InlineData("DELETE FROM titles WHERE developer_id = @id")]
    [InlineData("DELETE FROM builds WHERE title_id IN (SELECT id FROM titles WHERE developer_id = @id)")]
    [InlineData("UPDATE builds SET artifact_sha256 = repeat('c', 64) WHERE title_id IN (SELECT id FROM titles WHERE developer_id = @id)")]
    [InlineData("TRUNCATE builds CASCADE")]
    public async Task The_app_role_cannot_delete_from_the_catalog_or_change_a_build(string sql)
    {
        var (developer, _, _) = await SeedAsync();

        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            PostgresFixture.ExecuteAsync(postgres.AppConnectionString, sql, ("id", developer.Id)));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
    }

    [Theory]
    [InlineData("UPDATE builds SET size_bytes = 1 WHERE title_id = @id")]
    [InlineData("DELETE FROM builds WHERE title_id = @id")]
    public async Task Builds_are_immutable_even_for_the_table_owner(string sql)
    {
        var (_, title, _) = await SeedAsync();

        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            PostgresFixture.ExecuteAsync(postgres.MigratorConnectionString, sql, ("id", title.Id)));

        Assert.Equal(PostgresErrorCodes.RestrictViolation, ex.SqlState);
    }

    [Fact]
    public async Task A_title_cannot_be_deleted_from_under_its_builds_even_by_the_owner()
    {
        var (_, title, _) = await SeedAsync();

        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            PostgresFixture.ExecuteAsync(postgres.MigratorConnectionString, "DELETE FROM titles WHERE id = @id", ("id", title.Id)));

        // ON DELETE RESTRICT.
        Assert.Equal(PostgresErrorCodes.RestrictViolation, ex.SqlState);
        Assert.Contains("fk_builds_titles_title_id", ex.ConstraintName, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UPDATE titles SET price_amount = 99 WHERE id = @id")]
    [InlineData("UPDATE titles SET price_suggested = 1 WHERE id = @id")]
    [InlineData("UPDATE titles SET price_kind = NULL, price_unit = NULL, price_amount = NULL, price_suggested = NULL WHERE id = @id")]
    [InlineData("UPDATE titles SET slug = 'Bad Slug' WHERE id = @id")]
    [InlineData("UPDATE titles SET status = 'Approved' WHERE id = @id")]
    public async Task The_database_applies_the_same_title_rules(string sql)
    {
        var (_, title, _) = await SeedAsync();

        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            PostgresFixture.ExecuteAsync(postgres.AppConnectionString, sql, ("id", title.Id)));

        Assert.Equal(PostgresErrorCodes.CheckViolation, ex.SqlState);
    }

    private async Task<(Developer, Title, Build)> SeedAsync()
    {
        var accountId = await NewAccountAsync();
        var slug = "dev-" + Guid.NewGuid().ToString("N")[..12];
        var developer = new Developer(Guid.NewGuid(), accountId, slug, "Neon Studio", _now);
        var storefront = new Storefront(developer.Id, _now);
        storefront.Update("Games from the edge", "About us", "#00ff88", _now);

        var title = new Title(Guid.NewGuid(), developer.Id, "neon-dreams", "Neon Dreams", _now);
        title.UpdateStorePage("Neon Dreams", "A game", "Long text", "Any PC", ["violence"], _now);
        title.Classify(ContentClassification.Mature, adultTitlesOpen: false, _now);
        title.SetPrice(TitlePrice.PayWhatYouWant(PriceAmount.Usd(300), PriceAmount.Usd(1500)), _now);
        title.List(adultTitlesOpen: false, _now);

        var build = new Build(Guid.NewGuid(), title.Id, BuildOs.Linux, "1.0.0", new string('a', 64), 1234, "neon-dreams.tar.gz", _now);

        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        db.AddRange(developer, storefront, title, build);
        await db.SaveChangesAsync(Ct);
        return (developer, title, build);
    }

    private async Task<Guid> NewAccountAsync()
    {
        await using var db = PostgresFixture.CreateContext(postgres.AppConnectionString);
        var user = new FreesideUser { Id = Guid.NewGuid(), UserName = Guid.NewGuid().ToString("N"), CreatedAt = _now };
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user.Id;
    }
}
