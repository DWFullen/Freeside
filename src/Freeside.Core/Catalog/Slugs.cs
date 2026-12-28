using System.Collections.Frozen;

namespace Freeside.Core.Catalog;

/// <summary>
/// URL slugs for developers (<c>/{dev-slug}</c>, project.md §3.1) and titles. Lowercase ASCII
/// letters, digits and single hyphens between them, so a slug is the same in every browser and
/// can't imitate another one with look-alike characters.
/// </summary>
public static class Slugs
{
    public const int MinLength = 3;
    public const int MaxLength = 40;

    // Developer slugs share the site's root with its own pages, so these are never storefronts.
    private static readonly FrozenSet<string> _reserved = new[]
    {
        "about", "account", "accounts", "admin", "api", "assets", "auth", "browse", "cart", "checkout",
        "css", "dashboard", "developer", "developers", "docs", "download", "downloads", "feed", "freeside",
        "games", "healthz", "help", "img", "js", "legal", "library", "login", "logout", "media", "new", "orders", "payouts",
        "policy", "privacy", "receipts", "refunds", "search", "settings", "signin", "signup", "sprawl",
        "standards", "static", "status", "store", "support", "terms", "titles", "transparency",
        "webhooks", "well-known", "wwwroot",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsValid(string? slug)
    {
        if (slug is null || slug.Length is < MinLength or > MaxLength || slug[0] == '-' || slug[^1] == '-')
        {
            return false;
        }

        for (var i = 0; i < slug.Length; i++)
        {
            var c = slug[i];
            var ok = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') || (c == '-' && slug[i - 1] != '-');
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A valid slug that no site page uses.</summary>
    public static bool IsValidDeveloperSlug(string? slug) => IsValid(slug) && !_reserved.Contains(slug!);

    internal static string RequireDeveloper(string slug) =>
        IsValidDeveloperSlug(slug)
            ? slug
            : throw new ArgumentException($"'{slug}' isn't a valid developer slug: {_rule}, and not a reserved word.", nameof(slug));

    internal static string RequireTitle(string slug) =>
        IsValid(slug) ? slug : throw new ArgumentException($"'{slug}' isn't a valid title slug: {_rule}.", nameof(slug));

    private const string _rule = "3 to 40 lowercase letters, digits and single hyphens, starting and ending with a letter or digit";
}
