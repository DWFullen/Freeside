using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer.Titles;

/// <summary>The developer's titles (#68): the list, and a form to start a new one.</summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, TitleManagement titles) : PageModel
{
    [BindProperty]
    public string? Slug { get; set; }

    [BindProperty]
    public string? Name { get; set; }

    public IReadOnlyList<Title> Titles { get; private set; } = [];

    public string? DeveloperSlug { get; private set; }

    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync() => await LoadAsync() ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return NotFound();
        }

        try
        {
            var title = await titles.CreateAsync(Account(), Slug ?? "", Name ?? "", HttpContext.RequestAborted);
            return RedirectToPage("Edit", new { id = title.Id });
        }
        catch (TitleEditRefusedException ex)
        {
            Error = ex.Message;
            return Page();
        }
    }

    private async Task<bool> LoadAsync()
    {
        if (await titles.DeveloperAsync(Account(), HttpContext.RequestAborted) is not { } developer)
        {
            return false;
        }

        DeveloperSlug = developer.Slug;
        Titles = await titles.MineAsync(Account(), HttpContext.RequestAborted);
        return true;
    }

    private Guid Account() => Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;
}
