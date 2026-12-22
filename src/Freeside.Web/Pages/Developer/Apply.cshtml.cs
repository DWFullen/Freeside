using Freeside.Core.Onboarding;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Onboarding;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer;

/// <summary>The self-serve developer application (#75): studio, site verification, agreement, submit.</summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ApplyModel(UserManager<FreesideUser> users, TitleManagement titles, DeveloperApplications applications) : PageModel
{
    [BindProperty]
    public string? Slug { get; set; }

    [BindProperty]
    public string? DisplayName { get; set; }

    [BindProperty]
    public string? Site { get; set; }

    [BindProperty]
    public string? AgreementVersion { get; set; }

    public DeveloperApplication? Application { get; private set; }

    public bool HasEmail { get; private set; }

    public bool HasPasskey { get; private set; }

    public string? Error { get; private set; }

    public string? Message { get; private set; }

    public Task<IActionResult> OnGetAsync() => ShowAsync();

    public Task<IActionResult> OnPostSaveAsync() =>
        RunAsync(async ct =>
        {
            await applications.SaveAsync(Account(), (Slug ?? "").Trim().ToLowerInvariant(), DisplayName ?? "", Site ?? "", ct);
            return "Saved. Publish the verification line on your site, then check it.";
        });

    public Task<IActionResult> OnPostVerifyAsync() =>
        RunAsync(async ct => await applications.VerifySiteAsync(Account(), ct) switch
        {
            SiteCheck.Verified => "Your site is verified.",
            SiteCheck.Missing => throw new ApplicationRefusedException($"We couldn't find the line at {SiteVerifier.WellKnownPath} on your site. Check the file and try again."),
            _ => throw new ApplicationRefusedException("We couldn't reach your site over HTTPS. Try again in a few minutes."),
        });

    public Task<IActionResult> OnPostAgreeAsync() =>
        RunAsync(async ct =>
        {
            await applications.AcceptAgreementAsync(Account(), AgreementVersion ?? "", ct);
            return "Agreement accepted.";
        });

    public async Task<IActionResult> OnPostSubmitAsync()
    {
        try
        {
            if (await applications.SubmitAsync(Account(), HttpContext.RequestAborted) is not null)
            {
                return Redirect("/developer");
            }

            Message = "Submitted. A person will review your application; we'll email you the result.";
        }
        catch (ApplicationRefusedException ex)
        {
            Error = ex.Message;
        }

        return await ShowAsync();
    }

    private async Task<IActionResult> RunAsync(Func<CancellationToken, Task<string>> step)
    {
        try
        {
            Message = await step(HttpContext.RequestAborted);
        }
        catch (ApplicationRefusedException ex)
        {
            Error = ex.Message;
        }

        return await ShowAsync();
    }

    private async Task<IActionResult> ShowAsync()
    {
        var account = Account();
        if (await titles.DeveloperAsync(account, HttpContext.RequestAborted) is not null)
        {
            return Redirect("/developer");
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        HasEmail = user.Email is not null && user.EmailConfirmed;
        HasPasskey = (await users.GetPasskeysAsync(user)).Count > 0;
        Application = await applications.CurrentAsync(account, HttpContext.RequestAborted);
        if (Application is { IsLive: true } && Error is null)
        {
            Slug = Application.Slug;
            DisplayName = Application.DisplayName;
            Site = Application.Site;
        }

        return Page();
    }

    private Guid Account() => Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;
}
