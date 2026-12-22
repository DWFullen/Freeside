using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Dmca;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer.Dmca;

/// <summary>DMCA notices against the developer's titles, and the counter-notice form (#128).</summary>
[Authorize]
[EnableRateLimiting(Accounts.AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, TitleManagement titles, DmcaNotices notices) : PageModel
{
    [BindProperty]
    public Guid NoticeId { get; set; }

    [BindProperty]
    public CounterForm Counter { get; set; } = new();

    public IReadOnlyList<DmcaNotice> Notices { get; private set; } = [];

    public string? Error { get; private set; }

    public string? Message { get; private set; }

    public async Task<IActionResult> OnGetAsync() => await DeveloperIdAsync() is { } developer ? await ShowAsync(developer) : NotFound();

    public async Task<IActionResult> OnPostCounterAsync()
    {
        if (await DeveloperIdAsync() is not { } developer)
        {
            return NotFound();
        }

        try
        {
            var after = await notices.CounterAsync(developer, NoticeId, new DmcaCounterInput(Counter.Name ?? "", Counter.Contact ?? "", Counter.Statement ?? "", Counter.GoodFaithMistake, Counter.ConsentsToJurisdiction, Counter.Signature ?? ""), HttpContext.RequestAborted);
            Message = $"Counter-notice sent to the complainant. The title goes back on sale after {after:yyyy-MM-dd} unless they report a court action.";
        }
        catch (DmcaRefusedException ex)
        {
            Error = ex.Message;
        }

        return await ShowAsync(developer);
    }

    private async Task<IActionResult> ShowAsync(Guid developer)
    {
        Notices = await notices.ForDeveloperAsync(developer, HttpContext.RequestAborted);
        return Page();
    }

    private async Task<Guid?> DeveloperIdAsync() =>
        Guid.TryParse(users.GetUserId(User), out var account) && await titles.DeveloperAsync(account, HttpContext.RequestAborted) is { } developer ? developer.Id : null;

    public sealed class CounterForm
    {
        public string? Name { get; set; }

        public string? Contact { get; set; }

        public string? Statement { get; set; }

        public bool GoodFaithMistake { get; set; }

        public bool ConsentsToJurisdiction { get; set; }

        public string? Signature { get; set; }
    }
}
