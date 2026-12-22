using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Infrastructure;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Fees;
using Freeside.Web.Accounts;
using Freeside.Web.Checkout;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Web.Pages.Developer.Fees;

/// <summary>
/// The developer's fee account (#109, #110): the balance replayed from the ledger, each title's
/// listing fee, and paying it into the platform's own accounts (project.md §4.4, P1).
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, FreesideDbContext db, FeeAccounts accounts, PlatformPayments payments, TitleListing listing) : PageModel
{
    public FeeAccount Account { get; private set; } = FeeAccount.Empty;

    public IReadOnlyList<TitleRow> Titles { get; private set; } = [];

    public PlatformPaymentView? Payment { get; private set; }

    public string? Qr { get; private set; }

    public string? Error { get; private set; }

    /// <summary>Whole dollars to top up by, prefilled from a balance alert's link (#111, #112).</summary>
    [BindProperty]
    public int? TopUpDollars { get; set; }

    /// <summary>The link a balance alert carries: this page with the top-up form filled in. Paying still takes one tap and a POST.</summary>
    public static string TopUpLink(Uri publicOrigin, long usdCents)
    {
        ArgumentNullException.ThrowIfNull(publicOrigin);
        var dollars = Math.Clamp((usdCents + 99) / 100, PlatformPayments.MinTopUp.MinorUnits / 100, PlatformPayments.MaxTopUp.MinorUnits / 100);
        return new Uri(publicOrigin, $"/developer/fees?topup={dollars}#top-up").ToString();
    }

    public async Task<IActionResult> OnGetAsync(Guid? payment, int? topup)
    {
        TopUpDollars = topup;
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        if (payment is { } paymentId)
        {
            Payment = await payments.ViewAsync(developerId, paymentId, HttpContext.RequestAborted);
            if (Payment is { Payment.State: PlatformPaymentState.AwaitingPayment, PaymentUri: { } uri })
            {
                Qr = QrSvg.Render(uri, "Payment QR code");
            }
        }

        await LoadAsync(developerId);
        return Page();
    }

    public async Task<IActionResult> OnPostListingFeeAsync(Guid title)
    {
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        try
        {
            var started = await payments.StartListingFeeAsync(developerId, title, HttpContext.TraceIdentifier, HttpContext.RequestAborted);
            return RedirectToPage(new { payment = started.Id });
        }
        catch (PlatformPaymentRefusedException ex)
        {
            return await FailAsync(developerId, ex.Message);
        }
    }

    public async Task<IActionResult> OnPostTopUpAsync()
    {
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        if (TopUpDollars is not { } dollars || dollars <= 0)
        {
            return await FailAsync(developerId, "Enter a whole number of dollars.");
        }

        try
        {
            var started = await payments.StartTopUpAsync(developerId, new Core.Monetary.Money(dollars * 100L, Core.Monetary.Currency.Usd), HttpContext.TraceIdentifier, HttpContext.RequestAborted);
            return RedirectToPage(new { payment = started.Id });
        }
        catch (PlatformPaymentRefusedException ex)
        {
            return await FailAsync(developerId, ex.Message);
        }
    }

    public async Task<IActionResult> OnPostListAsync(Guid title)
    {
        if (await DeveloperIdAsync() is not { } developerId)
        {
            return NotFound();
        }

        try
        {
            await listing.ListAsync(developerId, title, User.Identity?.Name ?? "developer", HttpContext.TraceIdentifier, HttpContext.RequestAborted);
            return RedirectToPage();
        }
        catch (ListingRefusedException ex)
        {
            return await FailAsync(developerId, ex.Message);
        }
    }

    private async Task<IActionResult> FailAsync(Guid developerId, string message)
    {
        Error = message;
        Response.StatusCode = StatusCodes.Status400BadRequest;
        await LoadAsync(developerId);
        return Page();
    }

    private async Task LoadAsync(Guid developerId)
    {
        Account = await accounts.GetAsync(developerId, HttpContext.RequestAborted);
        var titles = await db.Titles.AsNoTracking().Where(t => t.DeveloperId == developerId).OrderBy(t => t.Name)
            .Select(t => new { t.Id, t.Name, t.Status }).ToListAsync(HttpContext.RequestAborted);
        var rows = new List<TitleRow>();
        foreach (var title in titles)
        {
            rows.Add(new TitleRow(title.Id, title.Name, title.Status, await payments.ListingFeePaidAsync(title.Id, HttpContext.RequestAborted)));
        }

        Titles = rows;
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

    public sealed record TitleRow(Guid Id, string Name, TitleStatus Status, bool ListingFeePaid);
}
