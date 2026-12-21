using System.Security.Claims;
using Freeside.Core.Orders;
using Freeside.Infrastructure.Artifacts;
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
public sealed class IndexModel(LibraryService library, DownloadService downloads, Microsoft.Extensions.Options.IOptions<ArtifactOptions> artifacts) : PageModel
{
    /// <summary>The download form redirects to the artifact store, which the page's CSP must allow.</summary>
    public override void OnPageHandlerExecuting(Microsoft.AspNetCore.Mvc.Filters.PageHandlerExecutingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.HttpContext.Response.Headers.ContentSecurityPolicy =
            Security.SecurityHeaders.ContentSecurityPolicyAllowingFormRedirectTo(artifacts.Value.DownloadOrigin);
    }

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

    /// <summary>
    /// A download (#101): checks the entitlement, then redirects to a URL for that one file that
    /// works for a few minutes. A POST, so another site can't spend the buyer's hourly downloads.
    /// </summary>
    public async Task<IActionResult> OnPostDownloadAsync(Guid build)
    {
        var holders = Holders(GuestLibraryCookie.Get(HttpContext));
        var decision = await downloads.AuthorizeAsync(holders, build, HttpContext.RequestAborted);
        if (decision.Url is { } url)
        {
            return Redirect(url.ToString());
        }

        (Response.StatusCode, Error) = decision.Refusal switch
        {
            DownloadRefusal.Frozen => (StatusCodes.Status403Forbidden, "Downloads for this title are paused while a refund or payment review finishes."),
            DownloadRefusal.RateLimited => (StatusCodes.Status429TooManyRequests, "That's a lot of downloads in an hour. Try again later."),
            DownloadRefusal.Unavailable => (StatusCodes.Status503ServiceUnavailable, "Downloads aren't available right now. Try again later."),
            _ => (StatusCodes.Status404NotFound, "That download isn't in your library."),
        };
        await LoadAsync(GuestLibraryCookie.Get(HttpContext));
        return Page();
    }

    public IActionResult OnPostForget()
    {
        GuestLibraryCookie.Clear(HttpContext);
        return RedirectToPage();
    }

    private async Task LoadAsync(IReadOnlyList<EntitlementHolder> guestHolders)
    {
        var holders = Holders(guestHolders);
        SignedIn = holders.Count > guestHolders.Count;
        GuestClaims = guestHolders.Count;
        Titles = await library.ForAsync(holders, HttpContext.RequestAborted);
    }

    private List<EntitlementHolder> Holders(IReadOnlyList<EntitlementHolder> guestHolders)
    {
        var holders = guestHolders.ToList();
        if (Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId))
        {
            holders.Add(EntitlementHolder.ForAccount(accountId));
        }

        return holders;
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.0} KB",
        _ => $"{bytes} bytes",
    };
}
