using Freeside.Core.Catalog;
using Freeside.Infrastructure.Catalog;
using Freeside.Web.Catalog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Freeside.Web.Pages;

/// <summary>Paged browsing (#71): new releases or updated titles, optionally one tag.</summary>
public sealed class BrowseModel(CatalogFeed feed, AgeGate ageGate) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Tag { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Sort { get; set; }

    [BindProperty(SupportsGet = true, Name = "page")]
    public int PageNumber { get; set; } = 1;

    public FeedPage Results { get; private set; } = new([], 1, false);

    public FeedOrder Order => Sort == "updated" ? FeedOrder.Updated : FeedOrder.NewReleases;

    public string? NormalizedTag { get; private set; }

    public bool AgeAttested { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        NormalizedTag = Title.NormalizeTag(Tag);
        if (Tag is not null && NormalizedTag is null)
        {
            return NotFound();
        }

        AgeAttested = await ageGate.IsAttestedAsync(HttpContext);
        Results = await feed.GetAsync(Order, AgeAttested, NormalizedTag, PageNumber, cancellationToken: HttpContext.RequestAborted);
        return Page();
    }

    public string Link(int page)
    {
        var query = new List<string>();
        if (NormalizedTag is not null)
        {
            query.Add("tag=" + Uri.EscapeDataString(NormalizedTag));
        }

        if (Order == FeedOrder.Updated)
        {
            query.Add("sort=updated");
        }

        if (page > 1)
        {
            query.Add("page=" + page.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return "/browse" + (query.Count > 0 ? "?" + string.Join('&', query) : "");
    }
}
