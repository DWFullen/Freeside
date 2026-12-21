using Freeside.Infrastructure;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Payouts;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Web.Pages.Developer.Payouts;

/// <summary>
/// The developer's on-chain payout key (#83): paste it, compare the first addresses with the
/// wallet, then submit it so the worker creates its watch-only BTCPay store. The key is never
/// logged or cached (AGENTS.md §2, invariant 8).
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class OnchainModel(UserManager<FreesideUser> users, FreesideDbContext db, OnchainPayoutIntake intake) : PageModel
{
    [BindProperty]
    public string? Key { get; set; }

    public OnchainPayoutPreview? Preview { get; private set; }

    public IReadOnlyList<OnchainPayoutStoreSummary> Stores { get; private set; } = [];

    public string? Error { get; private set; }

    public bool Submitted { get; private set; }

    public async Task<IActionResult> OnGetAsync(bool submitted = false)
    {
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        Submitted = submitted;
        Stores = await intake.StoresAsync(developerId, HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostPreviewAsync()
    {
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        Stores = await intake.StoresAsync(developerId, HttpContext.RequestAborted);
        try
        {
            Preview = intake.Preview(Key);
        }
        catch (PayoutKeyRejectedException ex)
        {
            return Fail(ex);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostSubmitAsync()
    {
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        try
        {
            await intake.SubmitAsync(developerId, Key, HttpContext.TraceIdentifier, HttpContext.RequestAborted);
        }
        catch (PayoutKeyRejectedException ex)
        {
            Stores = await intake.StoresAsync(developerId, HttpContext.RequestAborted);
            return Fail(ex);
        }

        return RedirectToPage(new { submitted = true });
    }

    private async Task<Guid?> DeveloperIdAsync()
    {
        if (await users.GetUserAsync(User) is not { } user)
        {
            return null;
        }

        var ids = await db.Developers.Where(d => d.AccountId == user.Id).Select(d => d.Id).Take(1).ToListAsync(HttpContext.RequestAborted);
        return ids.Count == 0 ? null : ids[0];
    }

    private PageResult Fail(PayoutKeyRejectedException ex)
    {
        // Never echo what was pasted: it may be a private key or seed words.
        Key = null;
        Error = ex.Message;
        Response.StatusCode = StatusCodes.Status400BadRequest;
        return Page();
    }
}
