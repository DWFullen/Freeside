using Freeside.Core.Catalog;

namespace Freeside.Core.Tests.Catalog;

/// <summary>project.md §3.1, §0.4 (adult holding queue), P3 and P10.</summary>
public sealed class CatalogModelTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private const string _sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("abc", true)]
    [InlineData("neon-dreams-2", true)]
    [InlineData("ab", false)]
    [InlineData("-abc", false)]
    [InlineData("abc-", false)]
    [InlineData("a--b", false)]
    [InlineData("ABC", false)]
    [InlineData("caf\u00e9", false)]
    [InlineData("a_b", false)]
    [InlineData("a b", false)]
    [InlineData("0123456789012345678901234567890123456789", true)]
    [InlineData("01234567890123456789012345678901234567890", false)]
    public void Slugs_are_lowercase_ascii_with_single_hyphens(string slug, bool valid) => Assert.Equal(valid, Slugs.IsValid(slug));

    [Theory]
    [InlineData("account")]
    [InlineData("checkout")]
    [InlineData("library")]
    [InlineData("healthz")]
    public void Site_paths_are_not_developer_slugs(string slug)
    {
        Assert.True(Slugs.IsValid(slug));
        Assert.False(Slugs.IsValidDeveloperSlug(slug));
        Assert.Throws<ArgumentException>(() => new Developer(Guid.NewGuid(), Guid.NewGuid(), slug, "Name", _now));
    }

    [Fact]
    public void A_developer_starts_active_and_can_pause_resume_and_close()
    {
        var developer = new Developer(Guid.NewGuid(), Guid.NewGuid(), "neon-studio", "  Neon Studio ", _now);
        Assert.Equal("Neon Studio", developer.DisplayName);
        Assert.True(developer.CanSell);

        developer.Pause(_now);
        Assert.False(developer.CanSell);
        developer.Pause(_now);
        developer.Resume(_now);
        Assert.True(developer.CanSell);

        developer.Close(_now.AddDays(1));
        Assert.Equal(DeveloperStatus.Closed, developer.Status);
        Assert.False(developer.CanSell);
        Assert.Equal(_now.AddDays(1), developer.UpdatedAt);
    }

    [Fact]
    public void Closing_is_final()
    {
        var developer = new Developer(Guid.NewGuid(), Guid.NewGuid(), "neon-studio", "Neon", _now);
        developer.Close(_now);

        Assert.Throws<InvalidOperationException>(() => developer.Resume(_now));
        Assert.Throws<InvalidOperationException>(() => developer.Pause(_now));
        Assert.Throws<InvalidOperationException>(() => developer.Rename("Other", _now));
    }

    [Fact]
    public void Times_must_be_utc() =>
        Assert.Throws<ArgumentException>(() => new Developer(Guid.NewGuid(), Guid.NewGuid(), "neon-studio", "Neon", _now.ToOffset(TimeSpan.FromHours(-5))));

    [Fact]
    public void A_title_cannot_be_listed_without_a_price()
    {
        var title = NewTitle();
        Assert.Throws<InvalidOperationException>(() => title.List(adultTitlesOpen: false, _now));

        title.SetPrice(TitlePrice.Free, _now);
        title.List(adultTitlesOpen: false, _now);

        Assert.True(title.IsOnSale);
        Assert.Equal(_now, title.FirstListedAt);
    }

    [Fact]
    public void Adult_titles_are_held_not_rejected_until_adult_titles_open()
    {
        var title = NewTitle();
        title.SetPrice(TitlePrice.Fixed(PriceAmount.Usd(999)), _now);
        title.Classify(ContentClassification.Adult, adultTitlesOpen: false, _now);

        title.List(adultTitlesOpen: false, _now);
        Assert.Equal(TitleStatus.Held, title.Status);
        Assert.Null(title.FirstListedAt);

        title.List(adultTitlesOpen: true, _now.AddDays(30));
        Assert.Equal(TitleStatus.Listed, title.Status);
        Assert.Equal(_now.AddDays(30), title.FirstListedAt);
    }

    [Fact]
    public void A_listed_title_reclassified_as_adult_moves_to_the_holding_queue()
    {
        var title = NewTitle();
        title.SetPrice(TitlePrice.Free, _now);
        title.List(adultTitlesOpen: false, _now);

        title.Classify(ContentClassification.Mature, adultTitlesOpen: false, _now);
        Assert.Equal(TitleStatus.Listed, title.Status);
        title.Classify(ContentClassification.Adult, adultTitlesOpen: false, _now);
        Assert.Equal(TitleStatus.Held, title.Status);
    }

    [Fact]
    public void Delisting_stops_sales_and_keeps_the_first_listing_date()
    {
        var title = NewTitle();
        Assert.Throws<InvalidOperationException>(() => title.Delist(_now));
        title.SetPrice(TitlePrice.Free, _now);
        title.List(adultTitlesOpen: false, _now);

        title.Delist(_now.AddDays(1));
        Assert.False(title.IsOnSale);
        title.List(adultTitlesOpen: false, _now.AddDays(2));
        Assert.Equal(_now, title.FirstListedAt);
    }

    [Fact]
    public void Content_descriptors_are_normalized_and_bounded()
    {
        var title = NewTitle();
        title.UpdateStorePage("Neon Dreams", "A game", null, null, ["Violence", " violence", "strong language"], _now);
        Assert.Equal(["strong language", "violence"], title.ContentDescriptors);

        Assert.Throws<ArgumentException>(() => title.UpdateStorePage("Neon", null, null, null, ["<script>"], _now));
        Assert.Throws<ArgumentException>(() => title.UpdateStorePage("Neon", null, null, null, Enumerable.Range(0, 21).Select(i => $"d{i}"), _now));
        Assert.Throws<ArgumentException>(() => title.UpdateStorePage("Neon\u0000", null, null, null, [], _now));
    }

    [Fact]
    public void The_price_round_trips_through_its_columns()
    {
        var title = NewTitle();
        var price = TitlePrice.PayWhatYouWant(PriceAmount.InSats(5_000), PriceAmount.InSats(20_000));
        title.SetPrice(price, _now);

        Assert.Equal(price, title.Price);
    }

    [Fact]
    public void Storefront_colors_are_lowercase_hex()
    {
        var storefront = new Storefront(Guid.NewGuid(), _now);
        storefront.Update(" Tagline ", null, "#a1b2c3", _now);
        Assert.Equal(("Tagline", "#a1b2c3"), (storefront.Tagline, storefront.AccentColor));

        Assert.Throws<ArgumentException>(() => storefront.Update(null, null, "#A1B2C3", _now));
        Assert.Throws<ArgumentException>(() => storefront.Update(null, null, "red", _now));
        Assert.Throws<ArgumentException>(() => storefront.Update(new string('x', 141), null, null, _now));
    }

    [Theory]
    [InlineData("1.0.0", "game.exe", true)]
    [InlineData("", "game.exe", false)]
    [InlineData(" 1.0", "game.exe", false)]
    [InlineData("1.0", "../game.exe", false)]
    [InlineData("1.0", "dir\\game.exe", false)]
    [InlineData("1.0", "game\".exe", false)]
    [InlineData("1.0", ".hidden", false)]
    [InlineData("1.0", "gam\u00e9.exe", false)]
    public void Builds_have_a_printable_version_and_a_plain_file_name(string version, string fileName, bool valid)
    {
        var create = () => new Build(Guid.NewGuid(), Guid.NewGuid(), BuildOs.Windows, version, _sha, 10, fileName, _now);
        if (valid)
        {
            Assert.Equal(version, create().Version);
        }
        else
        {
            Assert.Throws<ArgumentException>(create);
        }
    }

    [Theory]
    [InlineData("0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef")]
    [InlineData("g123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void A_build_is_addressed_by_a_lowercase_sha256(string sha) =>
        Assert.Throws<ArgumentException>(() => new Build(Guid.NewGuid(), Guid.NewGuid(), BuildOs.Linux, "1.0", sha, 10, "game.tar.gz", _now));

    [Fact]
    public void A_build_is_never_empty() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Build(Guid.NewGuid(), Guid.NewGuid(), BuildOs.MacOS, "1.0", _sha, 0, "game.dmg", _now));

    private static Title NewTitle() => new(Guid.NewGuid(), Guid.NewGuid(), "neon-dreams", "Neon Dreams", _now);
}
