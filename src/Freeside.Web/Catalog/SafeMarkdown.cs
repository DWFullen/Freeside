using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Html;

namespace Freeside.Web.Catalog;

/// <summary>
/// Renders developer-written Markdown (store pages, about pages, changelogs) as HTML that can't run
/// script or load anything from elsewhere (AGENTS.md §4.10). Raw HTML is shown as text, images are
/// replaced by their alt text, and only http, https and mailto links survive; the rest become plain
/// text. Links open with <c>rel="nofollow noopener noreferrer ugc"</c>.
/// </summary>
public static class SafeMarkdown
{
    private static readonly MarkdownPipeline _pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables()
        .UseEmphasisExtras()
        .Build();

    public static IHtmlContent Render(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return HtmlString.Empty;
        }

        var document = Markdown.Parse(markdown, _pipeline);
        foreach (var link in document.Descendants<LinkInline>().ToList())
        {
            if (link.IsImage || !IsSafe(link.Url))
            {
                Unwrap(link);
            }
            else
            {
                Harden(link);
            }
        }

        foreach (var autolink in document.Descendants<AutolinkInline>().ToList())
        {
            if (autolink.IsEmail || IsSafe(autolink.Url))
            {
                Harden(autolink);
            }
            else
            {
                autolink.ReplaceBy(new LiteralInline(autolink.Url));
            }
        }

        foreach (var reference in document.Descendants<LinkReferenceDefinitionGroup>().ToList())
        {
            reference.Parent?.Remove(reference);
        }

        return new HtmlString(document.ToHtml(_pipeline));
    }

    public static bool IsSafe(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeMailto);

    private static void Harden(Inline link) =>
        link.GetAttributes().AddPropertyIfNotExist("rel", "nofollow noopener noreferrer ugc");

    // Keep what the reader would see (link text, or an image's alt text) as plain inlines.
    private static void Unwrap(LinkInline link)
    {
        var text = link.IsImage ? new LiteralInline(string.Concat(link.Descendants<LiteralInline>().Select(l => l.Content.ToString()))) : null;
        if (text is not null)
        {
            link.ReplaceBy(text);
            return;
        }

        Inline anchor = link;
        foreach (var child in link.ToList())
        {
            child.Remove();
            anchor.InsertAfter(child);
            anchor = child;
        }

        link.Remove();
    }
}
