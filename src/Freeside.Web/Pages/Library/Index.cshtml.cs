using System.Security.Claims;
using Freeside.Core.Orders;
using Freeside.Infrastructure.Checkout;
using Freeside.Infrastructure.Library;
using Freeside.Web.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Library;

/// <summary>
/// Everything the buyer owns (#100): signed in, the account's titles; as a guest, the titles of
/// the claim codes opened in this browser. Ownership never depends on the title or developer
/// still being on sale (P3).
/// </summary>
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(LibraryService library) : PageModel
{
    [BindProperty]
    public string? ClaimCode { get; set; }

    public IReadOnlyList<LibraryTitle> Titles { get; private set; } = [];

    public bool SignedIn { get; private set; }

    public int GuestClaims { get; private set; }

    public string? Error { get; private set; }

    public async Task OnGetAsync() => await LoadAsync(GuestLibraryCookie.Get(HttpContext));

    [EnableRateLimiting(Accounts.AuthenticationSetup.RateLimitPolicy)]
    public async Task<IActionResult> OnPostClaimAsync()
    {
        var code = (ClaimCode ?? "").Trim();
        EntitlementHolder? holder = code.Length is >= 40 and <= 64 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? EntitlementHolder.ForClaimTokenHash(ClaimTokens.Hash(code))
            : null;
        if (holder is null || !await library.IsKnownClaimAsync(holder, HttpContext.RequestAborted))
        {
            Error = "That claim code doesn't match a purchase.";
            await LoadAsync(GuestLibraryCookie.Get(HttpContext));
            return Page();
        }

        GuestLibraryCookie.Add(HttpContext, holder);
        return RedirectToPage();
    }

    public IActionResult OnPostForget()
    {
        GuestLibraryCookie.Clear(HttpContext);
        return RedirectToPage();
    }

    private async Task LoadAsync(IReadOnlyList<EntitlementHolder> guestHolders)
    {
        var holders = guestHolders.ToList();
        if (Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId))
        {
            SignedIn = true;
            holders.Add(EntitlementHolder.ForAccount(accountId));
        }

        GuestClaims = guestHolders.Count;
        Titles = await library.ForAsync(holders, HttpContext.RequestAborted);
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.0} KB",
        _ => $"{bytes} bytes",
    };
}
