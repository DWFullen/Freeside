using System.Security.Claims;
using Freeside.Core.Catalog;
using Freeside.Infrastructure;
using Freeside.Infrastructure.Checkout;
using Freeside.Web.Checkout;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Web.Pages.Checkout;

/// <summary>
/// Buy one title (#91): the buyer gives their US state and ZIP (P5), and an amount for
/// pay-what-you-want, then pays on the next page. Creating payment requests is rate-limited.
/// </summary>
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class StartModel(FreesideDbContext db, CheckoutService checkout) : PageModel
{
    public const string ClaimTokenKey = "Freeside.Checkout.ClaimToken";

    [BindProperty(SupportsGet = true)]
    public string Developer { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public string Title { get; set; } = "";

    [BindProperty]
    public string? UsState { get; set; }

    [BindProperty]
    public string? Zip { get; set; }

    [BindProperty]
    public long? Offer { get; set; }

    public string? TitleName { get; private set; }

    public string? DeveloperName { get; private set; }

    public TitlePrice? Price { get; private set; }

    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync() => await LoadAsync() ? Page() : NotFound();

    [EnableRateLimiting(Accounts.AuthenticationSetup.RateLimitPolicy)]
    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return NotFound();
        }

        try
        {
            var accountId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
            var started = await checkout.StartAsync(
                new CheckoutRequest(Developer, Title, (UsState ?? "").Trim().ToUpperInvariant(), (Zip ?? "").Trim(), Offer, accountId),
                HttpContext.RequestAborted);
            CheckoutCookie.Set(HttpContext, started.OrderId);
            if (started.ClaimToken is not null)
            {
                TempData[ClaimTokenKey] = started.ClaimToken;
            }

            return RedirectToPage("/Checkout/Pay");
        }
        catch (CheckoutRefusedException ex)
        {
            Error = ex.Message;
            return Page();
        }
    }

    private async Task<bool> LoadAsync()
    {
        var item = await (
                from developer in db.Developers.AsNoTracking()
                join title in db.Titles.AsNoTracking() on developer.Id equals title.DeveloperId
                where developer.Slug == Developer && title.Slug == Title
                select new { Developer = developer.DisplayName, Title = title })
            .SingleOrDefaultAsync(HttpContext.RequestAborted);
        if (item is null || !item.Title.IsOnSale)
        {
            return false;
        }

        TitleName = item.Title.Name;
        DeveloperName = item.Developer;
        Price = item.Title.Price;
        return true;
    }
}
