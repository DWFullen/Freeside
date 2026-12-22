using Freeside.Infrastructure.Payouts.Signed;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Payouts;

/// <summary>
/// The cancel link from a payout-change notice (#86; payments.md §3.4 step 5). It works without
/// signing in and without the Nostr key: the link itself is the proof, and it can only cancel.
/// GET only shows the change, so a mail scanner that follows the link cancels nothing.
/// </summary>
[EnableRateLimiting(Accounts.AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CancelModel : PageModel
{
    [BindProperty(SupportsGet = true, Name = "t")]
    public string? Token { get; set; }

    public bool Valid { get; private set; }

    public bool? Cancelled { get; private set; }

    public IActionResult OnGet()
    {
        Valid = Configs() is { } configs && configs.ReadCancelToken(Token) is not null;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (Configs() is not { } configs || configs.ReadCancelToken(Token) is not { } target)
        {
            return Page();
        }

        Valid = true;
        Cancelled = await configs.CancelPendingAsync(target.DeveloperId, target.EventId, "cancel-link", HttpContext.TraceIdentifier, HttpContext.RequestAborted);
        return Page();
    }

    private PayoutConfigs? Configs() => HttpContext.RequestServices.GetService(typeof(PayoutConfigs)) as PayoutConfigs;
}
