using Freeside.Infrastructure.Catalog;
using Freeside.Web.Catalog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Freeside.Web.Pages.Storefront;

/// <summary>A developer's storefront at <c>/{dev-slug}</c> (#69).</summary>
public sealed class IndexModel(Storefronts storefronts, AgeGate ageGate) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string Developer { get; set; } = "";

    public StorefrontView View { get; private set; } = null!;

    public bool AgeAttested { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        AgeAttested = await ageGate.IsAttestedAsync(HttpContext);
        if (await storefronts.GetAsync(Developer, AgeAttested, HttpContext.RequestAborted) is not { } view)
        {
            return NotFound();
        }

        View = view;
        return Page();
    }
}
