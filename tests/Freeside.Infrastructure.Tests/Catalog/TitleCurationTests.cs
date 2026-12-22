using Freeside.Infrastructure.Catalog;

namespace Freeside.Infrastructure.Tests.Catalog;

/// <summary>Name normalization and similarity for collision checks (#78).</summary>
public sealed class TitleCurationTests
{
    [Theory]
    [InlineData("The Star-Fall Odyssey!", "starfallodyssey")]
    [InlineData("Pokémon Café", "pokemoncafe")]
    [InlineData("  DOOM  2 ", "doom2")]
    [InlineData("The", "the")]
    public void Names_normalize_to_letters_and_digits(string name, string expected) =>
        Assert.Equal(expected, TitleCuration.Normalize(name));

    [Theory]
    [InlineData("starfallodyssey", "starfallodyssey", true)]
    [InlineData("starfallodyssey", "starfallodyssy", true)]
    [InlineData("starfallodyssey", "starfallodysy", true)]
    [InlineData("starfall", "starfail", true)]
    [InlineData("starfall", "starfxil", false)]
    [InlineData("doom", "dooms", false)]
    [InlineData("doom", "doom", true)]
    [InlineData("", "", false)]
    public void Similar_allows_more_edits_for_longer_names(string a, string b, bool similar) =>
        Assert.Equal(similar, TitleCuration.Similar(a, b));
}
