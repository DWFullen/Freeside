using Freeside.Infrastructure.Catalog;
using Freeside.Web.Catalog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages;

/// <summary>Catalog search (#72): titles and developers, with the feed's visibility rules.</summary>
[EnableRateLimiting(CatalogWebSetup.SearchRateLimitPolicy)]
public sealed class SearchModel(CatalogSearch search, AgeGate ageGate) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    [BindProperty(SupportsGet = true, Name = "page")]
    public int PageNumber { get; set; } = 1;

    public string? Query { get; private set; }

    public FeedPage Results { get; private set; } = new([], 1, false);

    public bool AgeAttested { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Query = CatalogSearch.Normalize(Q);
        AgeAttested = await ageGate.IsAttestedAsync(HttpContext);
        Results = await search.SearchAsync(Query, AgeAttested, PageNumber, HttpContext.RequestAborted);
        return Page();
    }

    public string Link(int page) =>
        "/search?q=" + Uri.EscapeDataString(Query ?? "") + (page > 1 ? "&page=" + page.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
}
