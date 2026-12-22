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

namespace Freeside.Web.Pages.Developer.Refunds;

/// <summary>The developer's refund queue (#117): open requests with the time left under the 7-day SLA.</summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, TitleManagement titles, RefundRequests refunds, RefundExecution execution, RefundSla sla, TimeProvider time) : PageModel
{
    [BindProperty]
    public string? Reason { get; set; }

    [BindProperty]
    public string? Proof { get; set; }

    [BindProperty]
    public string? PaidInvoice { get; set; }

    public string? Error { get; private set; }

    public string? Done { get; private set; }

    /// <summary>Approve: the buyer's downloads pause until the refund is done (#118).</summary>
    public Task<IActionResult> OnPostApproveAsync(Guid id) =>
        ActAsync("Approved. Send the refund from your wallet, then record it here.", () => execution.ApproveAsync(Account(), id, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostDeclineAsync(Guid id) =>
        ActAsync("Declined.", () => execution.DeclineAsync(Account(), id, Reason, HttpContext.RequestAborted));

    public Task<IActionResult> OnPostSentAsync(Guid id) =>
        ActAsync("Recorded.", () => execution.RecordSentAsync(Account(), id, Proof, PaidInvoice, HttpContext.RequestAborted));

    private async Task<IActionResult> ActAsync(string done, Func<Task> act)
    {
        try
        {
            await act();
            Done = done;
        }
        catch (RefundRefusedException ex)
        {
            Error = ex.Message;
        }
        catch (RefundNotFoundException)
        {
            return NotFound();
        }

        return await OnGetAsync();
    }

    private Guid Account() => Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;

    public IReadOnlyList<(RefundRequest Request, string TitleName)> Queue { get; private set; } = [];

    public DateTimeOffset Now { get; private set; }

    public int Strikes { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var account = Account();
        if (await titles.DeveloperAsync(account, HttpContext.RequestAborted) is not { } developer)
        {
            return NotFound();
        }

        Now = time.GetUtcNow();
        Queue = await refunds.QueueAsync(account, HttpContext.RequestAborted);
        Strikes = await sla.StrikesAsync(developer.Id, HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>"3 days 4 hours left" or "overdue by 2 hours", whole hours, no floating point.</summary>
    public static string TimeLeft(DateTimeOffset due, DateTimeOffset now)
    {
        var left = due - now;
        var hours = Math.Abs(left.Ticks) / TimeSpan.TicksPerHour;
        var text = hours >= 24 ? $"{hours / 24} days {hours % 24} hours" : $"{hours} hours";
        return left >= TimeSpan.Zero ? $"{text} left" : $"overdue by {text}";
    }
}
