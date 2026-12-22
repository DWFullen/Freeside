using Freeside.Infrastructure.Catalog;
using Freeside.Web.Catalog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Freeside.Web.Pages.Product;

/// <summary>A title's product page at <c>/{dev-slug}/{title-slug}</c> (#70). Mature titles ask for the age gate first.</summary>
public sealed class IndexModel(ProductPages products, AgeGate ageGate) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string Developer { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public string Title { get; set; } = "";

    public ProductView View { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync()
    {
        if (await products.GetAsync(Developer, Title, HttpContext.RequestAborted) is not { } view)
        {
            return NotFound();
        }

        if (view.NeedsAgeGate && !await ageGate.IsAttestedAsync(HttpContext))
        {
            return Redirect(AgeGate.GatePath($"/{view.Developer.Slug}/{view.Title.Slug}"));
        }

        View = view;
        return Page();
    }
}
