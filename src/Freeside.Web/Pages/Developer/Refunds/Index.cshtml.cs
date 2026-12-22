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
public sealed class IndexModel(UserManager<FreesideUser> users, TitleManagement titles, RefundRequests refunds, TimeProvider time) : PageModel
{
    public IReadOnlyList<(RefundRequest Request, string TitleName)> Queue { get; private set; } = [];

    public DateTimeOffset Now { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var account = Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;
        if (await titles.DeveloperAsync(account, HttpContext.RequestAborted) is null)
        {
            return NotFound();
        }

        Now = time.GetUtcNow();
        Queue = await refunds.QueueAsync(account, HttpContext.RequestAborted);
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
