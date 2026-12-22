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

    [BindProperty]
    public int RefundWindowDays { get; set; } = Core.Catalog.RefundPolicy.FloorDays;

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

    /// <summary>A refund window longer than the 30-day floor (#117).</summary>
    public async Task<IActionResult> OnPostRefundWindowAsync()
    {
        var days = RefundWindowDays;
        if (!await LoadAsync())
        {
            return NotFound();
        }

        try
        {
            await storefronts.SetRefundWindowAsync(Account(), days, HttpContext.RequestAborted);
            RefundWindowDays = days;
            Saved = true;
        }
        catch (TitleEditRefusedException ex)
        {
            Error = ex.Message;
        }

        var mine = await storefronts.MineAsync(Account(), HttpContext.RequestAborted);
        (Tagline, About, AccentColor) = (mine?.Tagline, mine?.About, mine?.AccentColor);
        return Page();
    }

    private async Task<bool> LoadAsync()
    {
        var developer = await titles.DeveloperAsync(Account(), HttpContext.RequestAborted);
        DeveloperSlug = developer?.Slug;
        RefundWindowDays = developer?.RefundWindowDays ?? RefundWindowDays;
        return DeveloperSlug is not null;
    }

    private Guid Account() => Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;
}
