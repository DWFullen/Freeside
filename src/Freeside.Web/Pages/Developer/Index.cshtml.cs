using Freeside.Core.Refunds;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Refunds;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer;

/// <summary>The developer dashboard (#74): sales from the ledger, order lookup, the refund queue and the fee account.</summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, TitleManagement titles, DeveloperDashboard dashboard, RefundRequests refunds, RefundSla sla, TimeProvider time) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public SalesPeriod Period { get; set; } = SalesPeriod.Last30Days;

    [BindProperty(SupportsGet = true, Name = "order")]
    public string? OrderQuery { get; set; }

    public string DeveloperName { get; private set; } = "";

    public string DeveloperSlug { get; private set; } = "";

    public IReadOnlyList<TitleSales> Sales { get; private set; } = [];

    public DeveloperOrderView? Order { get; private set; }

    public string? OrderError { get; private set; }

    public FeeSummary Fees { get; private set; } = null!;

    public int OpenRefunds { get; private set; }

    public DateTimeOffset? NextRefundDue { get; private set; }

    public int Strikes { get; private set; }

    public DateTimeOffset Now { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var account = Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;
        if (await titles.DeveloperAsync(account, HttpContext.RequestAborted) is not { } developer)
        {
            return NotFound();
        }

        if (!Enum.IsDefined(Period))
        {
            Period = SalesPeriod.Last30Days;
        }

        DeveloperName = developer.DisplayName;
        DeveloperSlug = developer.Slug;
        Now = time.GetUtcNow();
        Sales = await dashboard.SalesAsync(developer.Id, Period, HttpContext.RequestAborted);
        Fees = await dashboard.FeesAsync(developer.Id, HttpContext.RequestAborted);
        Strikes = await sla.StrikesAsync(developer.Id, HttpContext.RequestAborted);
        var open = (await refunds.QueueAsync(account, HttpContext.RequestAborted)).Where(r => r.Request.AwaitsDeveloper).ToList();
        OpenRefunds = open.Count;
        NextRefundDue = open.Count == 0 ? null : open.Min(r => r.Request.DueAt);

        if (!string.IsNullOrWhiteSpace(OrderQuery))
        {
            Order = Guid.TryParse(OrderQuery.Trim(), out var orderId)
                ? await dashboard.OrderAsync(developer.Id, orderId, HttpContext.RequestAborted)
                : null;
            OrderError = Order is null ? "No order of yours has that ID." : null;
        }

        return Page();
    }
}
