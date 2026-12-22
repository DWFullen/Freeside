using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer.Storefront;

/// <summary>The developer edits their storefront's tagline, about page and accent colour (#69).</summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, TitleManagement titles, Storefronts storefronts) : PageModel
{
    [BindProperty]
    public string? Tagline { get; set; }

    [BindProperty]
    public string? About { get; set; }

    [BindProperty]
    public string? AccentColor { get; set; }

    public string? DeveloperSlug { get; private set; }

    public string? Error { get; private set; }

    public bool Saved { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync())
        {
            return NotFound();
        }

        var mine = await storefronts.MineAsync(Account(), HttpContext.RequestAborted);
        Tagline = mine?.Tagline;
        About = mine?.About;
        AccentColor = mine?.AccentColor;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return NotFound();
        }

        try
        {
            await storefronts.UpdateAsync(Account(), Tagline, About, AccentColor, HttpContext.RequestAborted);
            Saved = true;
        }
        catch (TitleEditRefusedException ex)
        {
            Error = ex.Message;
        }

        return Page();
    }

    private async Task<bool> LoadAsync()
    {
        DeveloperSlug = (await titles.DeveloperAsync(Account(), HttpContext.RequestAborted))?.Slug;
        return DeveloperSlug is not null;
    }

    private Guid Account() => Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;
}
