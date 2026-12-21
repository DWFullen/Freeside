namespace Freeside.Core.Catalog;

/// <summary>
/// A developer's storefront at <c>/{dev-slug}</c>: branding and an about page (project.md §3.1).
/// One per developer. Images come with the asset pipeline (#69); custom domains are later.
/// </summary>
public sealed class Storefront
{
    public const int MaxTaglineLength = 140;
    public const int MaxAboutLength = 20_000;

    private Storefront()
    {
    }

    public Storefront(Guid developerId, DateTimeOffset now)
    {
        if (developerId == Guid.Empty)
        {
            throw new ArgumentException("A storefront needs a developer.", nameof(developerId));
        }

        DeveloperId = developerId;
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    public Guid DeveloperId { get; private set; }

    public string? Tagline { get; private set; }

    /// <summary>The about page, as Markdown. Rendered with raw HTML disabled.</summary>
    public string? About { get; private set; }

    /// <summary>An accent colour as <c>#rrggbb</c>, lowercase, or null for the site default.</summary>
    public string? AccentColor { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void Update(string? tagline, string? about, string? accentColor, DateTimeOffset now)
    {
        Tagline = Text.Optional(tagline, MaxTaglineLength, nameof(tagline));
        About = Text.Optional(about, MaxAboutLength, nameof(about));
        AccentColor = Color(accentColor);
        UpdatedAt = Text.Utc(now, nameof(now));
    }

    private static string? Color(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var ok = value.Length == 7 && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept(CharSets.LowerHex) < 0;
        return ok ? value : throw new ArgumentException("The accent colour must be #rrggbb in lowercase hex.", nameof(value));
    }
}
