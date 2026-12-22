using Freeside.Infrastructure.Catalog;
using Freeside.Web.Catalog;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Freeside.Web.Pages;

/// <summary>The main page (#71): new releases and recently updated titles across all developers.</summary>
public sealed class IndexModel(CatalogFeed feed, AgeGate ageGate) : PageModel
{
    public const int Shown = 12;

    public FeedPage NewReleases { get; private set; } = new([], 1, false);

    public FeedPage Updated { get; private set; } = new([], 1, false);

    public bool AgeAttested { get; private set; }

    public async Task OnGetAsync()
    {
        AgeAttested = await ageGate.IsAttestedAsync(HttpContext);
        NewReleases = await feed.GetAsync(FeedOrder.NewReleases, AgeAttested, pageSize: Shown, cancellationToken: HttpContext.RequestAborted);
        Updated = await feed.GetAsync(FeedOrder.Updated, AgeAttested, pageSize: Shown, cancellationToken: HttpContext.RequestAborted);
    }
}
