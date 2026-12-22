using System.Collections.Frozen;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Freeside.Web.Pages.Policies;

/// <summary>
/// The public policy pages (#129, #130, #127): the content standards, the ownership and wind-down
/// policy, and the privacy notice, rendered from the versioned Markdown in <c>docs/policies</c>, so the page is always the
/// text in the repository. Changing the first two takes public notice plus an ADR (P10, §7).
/// </summary>
[ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any)]
public sealed class ShowModel : PageModel
{
    private static readonly FrozenDictionary<string, string> _titles = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["content-standards"] = "Content standards",
        ["ownership"] = "What you own",
        ["privacy"] = "Privacy",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, IHtmlContent> _pages = _titles.Keys.ToFrozenDictionary(k => k, Load, StringComparer.Ordinal);

    public string Title { get; private set; } = "";

    public IHtmlContent Body { get; private set; } = HtmlString.Empty;

    public IActionResult OnGet(string slug)
    {
        if (slug is null || !_pages.TryGetValue(slug, out var body))
        {
            return NotFound();
        }

        Title = _titles[slug];
        Body = body;
        return Page();
    }

    private static IHtmlContent Load(string slug)
    {
        using var stream = typeof(ShowModel).Assembly.GetManifestResourceStream($"policies.{slug}.md")
            ?? throw new InvalidOperationException($"The policy {slug} isn't embedded.");
        using var reader = new StreamReader(stream);

        // Links into the repository become plain text; the page stands alone.
        return Catalog.SafeMarkdown.Render(reader.ReadToEnd());
    }
}
