using System.Security.Claims;
using Freeside.Core.Orders;
using Freeside.Infrastructure.Refunds;
using Freeside.Web.Accounts;
using Freeside.Web.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Library;

/// <summary>
/// Ask for a refund of one purchase (#117): the window, the amount, and where the buyer wants the
/// money. The developer sends it from their own wallet; Freeside never holds or sends it.
/// </summary>
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
public sealed class RefundModel(RefundRequests refunds, RefundExecution execution) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid Id { get; set; }

    [BindProperty]
    public string? Destination { get; set; }

    [BindProperty]
    public string? Note { get; set; }

    public RefundOffer Offer { get; private set; } = null!;

    public string? Error { get; private set; }

    public bool Requested { get; private set; }

    public async Task<IActionResult> OnGetAsync() => await LoadAsync() ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync()
    {
        try
        {
            await refunds.RequestAsync(Holders(), Id, Destination, Note, HttpContext.RequestAborted);
            Requested = true;
        }
        catch (RefundRefusedException ex)
        {
            Error = ex.Message;
        }

        return await LoadAsync() ? Page() : NotFound();
    }

    /// <summary>The buyer says the refund arrived (#118).</summary>
    public Task<IActionResult> OnPostReceivedAsync(Guid request) =>
        ActAsync(() => execution.ConfirmReceivedAsync(Holders(), request, HttpContext.RequestAborted));

    /// <summary>The buyer says it didn't. An operator looks into it.</summary>
    public Task<IActionResult> OnPostNotReceivedAsync(Guid request) =>
        ActAsync(() => execution.DisputeAsync(Holders(), request, HttpContext.RequestAborted));

    private async Task<IActionResult> ActAsync(Func<Task> act)
    {
        try
        {
            await act();
        }
        catch (RefundRefusedException ex)
        {
            Error = ex.Message;
        }
        catch (RefundNotFoundException)
        {
            return NotFound();
        }

        return await LoadAsync() ? Page() : NotFound();
    }

    private async Task<bool> LoadAsync()
    {
        if (await refunds.OfferAsync(Holders(), Id, HttpContext.RequestAborted) is not { } offer)
        {
            return false;
        }

        Offer = offer;
        return true;
    }

    private List<EntitlementHolder> Holders()
    {
        var holders = GuestLibraryCookie.Get(HttpContext).ToList();
        if (Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId))
        {
            holders.Add(EntitlementHolder.ForAccount(accountId));
        }

        return holders;
    }
}
