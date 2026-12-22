using Freeside.Core.Orders;
using Freeside.Infrastructure.Artifacts;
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

// On the class: Razor Pages reads endpoint metadata from the page model, not from handler
// methods, so a handler-level attribute is silently ignored. The policy leaves GETs unlimited.
[EnableRateLimiting(Accounts.AuthenticationSetup.RateLimitPolicy)]
public sealed class IndexModel(LibraryService library, ClaimCodes claimCodes, DownloadService downloads, Microsoft.Extensions.Options.IOptions<ArtifactOptions> artifacts) : PageModel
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

    public async Task OnGetAsync() => await LoadAsync();

    private static readonly System.Text.Json.JsonSerializerOptions _export = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    /// <summary>
    /// The whole library as JSON, with signed receipts and the receipt keys (#102; project.md §7),
    /// so the buyer can prove ownership and check downloads without Freeside.
    /// </summary>
    public async Task<IActionResult> OnGetExportAsync()
    {
        var holders = await BuyerHolders.ResolveAsync(HttpContext);
        if (holders.Count == 0)
        {
            return RedirectToPage();
        }

        var export = await library.ExportAsync(holders, Request.Host.Host, DateTimeOffset.UtcNow, HttpContext.RequestAborted);
        var file = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(export, _export);
        return File(file, "application/json", $"freeside-library-{DateTimeOffset.UtcNow:yyyy-MM-dd}.json");
    }

    /// <summary>The new code after a replacement, shown once.</summary>
    public string? NewCode { get; private set; }

    public string? Notice { get; private set; }

    /// <summary>Opens a claim code in this browser, or, signed in, adds it to the account.</summary>
    public async Task<IActionResult> OnPostClaimAsync()
    {
        var holder = ClaimCodes.Parse(ClaimCode);
        if (holder is null || !await claimCodes.IsLiveAsync(holder, HttpContext.RequestAborted))
        {
            Error = "That claim code doesn't match a purchase.";
            await LoadAsync();
            return Page();
        }

        if (BuyerHolders.AccountId(User) is { } accountId)
        {
            return await AttachAsync([holder], accountId);
        }

        GuestLibraryCookie.Add(HttpContext, holder);
        return RedirectToPage();
    }

    /// <summary>Adds the claim codes opened in this browser to the signed-in account (#98).</summary>
    public async Task<IActionResult> OnPostAttachAsync()
    {
        if (BuyerHolders.AccountId(User) is not { } accountId)
        {
            return Challenge();
        }

        return await AttachAsync(GuestLibraryCookie.Get(HttpContext), accountId);
    }

    /// <summary>
    /// Replaces a claim code that may have leaked (#98). The buyer types the old code, proving they
    /// hold it; the old code stops working and the new one is shown once.
    /// </summary>
    public async Task<IActionResult> OnPostReplaceAsync()
    {
        var holder = ClaimCodes.Parse(ClaimCode);
        try
        {
            if (holder is null)
            {
                throw new ClaimCodeRefusedException("That claim code doesn't match a purchase.");
            }

            NewCode = await claimCodes.ReplaceAsync(holder, HttpContext.RequestAborted);
            var fresh = ClaimCodes.Parse(NewCode)!;
            GuestLibraryCookie.Replace(HttpContext, holder, fresh);
            await LoadAsync([.. GuestLibraryCookie.Get(HttpContext).Where(h => h != holder), fresh]);
        }
        catch (ClaimCodeRefusedException ex)
        {
            Error = ex.Message;
            await LoadAsync();
        }

        return Page();
    }

    private async Task<IActionResult> AttachAsync(IReadOnlyList<Core.Orders.EntitlementHolder> codes, Guid accountId)
    {
        var added = 0;
        foreach (var code in codes)
        {
            try
            {
                await claimCodes.AttachAsync(code, accountId, HttpContext.RequestAborted);
                added++;
            }
            catch (ClaimCodeRefusedException)
            {
                // Already added or replaced: nothing to do for this one.
            }
        }

        GuestLibraryCookie.Clear(HttpContext);
        Notice = added == 1 ? "Added 1 purchase to your account." : $"Added {added} purchases to your account.";
        await LoadAsync([]);
        return Page();
    }

    /// <summary>
    /// A download (#101): checks the entitlement, then redirects to a URL for that one file that
    /// works for a few minutes. A POST, so another site can't spend the buyer's hourly downloads.
    /// </summary>
    public async Task<IActionResult> OnPostDownloadAsync(Guid build)
    {
        var holders = await BuyerHolders.ResolveAsync(HttpContext);
        var decision = await downloads.AuthorizeAsync(holders, build, HttpContext.RequestAborted);
        if (decision.Url is { } url)
        {
            return Redirect(url.ToString());
        }

        (Response.StatusCode, Error) = decision.Refusal switch
        {
            DownloadRefusal.Frozen => (StatusCodes.Status403Forbidden, "Downloads for this title are paused while a refund or payment review finishes."),
            DownloadRefusal.Blocked => (StatusCodes.Status410Gone, "That file was found to contain malware, so Freeside no longer serves it. If you have a copy, delete it."),
            DownloadRefusal.RateLimited => (StatusCodes.Status429TooManyRequests, "That's a lot of downloads in an hour. Try again later."),
            DownloadRefusal.Unavailable => (StatusCodes.Status503ServiceUnavailable, "Downloads aren't available right now. Try again later."),
            _ => (StatusCodes.Status404NotFound, "That download isn't in your library."),
        };
        await LoadAsync();
        return Page();
    }

    public IActionResult OnPostForget()
    {
        GuestLibraryCookie.Clear(HttpContext);
        return RedirectToPage();
    }

    private Task LoadAsync() => LoadAsync(GuestLibraryCookie.Get(HttpContext));

    private async Task LoadAsync(IReadOnlyList<EntitlementHolder> guestHolders)
    {
        var accountId = BuyerHolders.AccountId(User);
        SignedIn = accountId is not null;
        GuestClaims = guestHolders.Count;
        var holders = await claimCodes.HoldersAsync(accountId, guestHolders, HttpContext.RequestAborted);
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
