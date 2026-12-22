using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Catalog;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Web.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Developer.Payouts;

/// <summary>
/// Payout setup (#76, #84, #88): register the Nostr key pinned on the developer's site, enter
/// destinations, sign the config in the developer's own signer, submit. The secret key never
/// reaches this server.
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(UserManager<FreesideUser> users, TitleManagement titles) : PageModel
{
    // Registered only where signed payouts are configured (Payouts:Signed:Host).
    private PayoutSetup Setup => HttpContext.RequestServices.GetRequiredService<PayoutSetup>();

    private PayoutConfigs Configs => HttpContext.RequestServices.GetRequiredService<PayoutConfigs>();

    public bool Configured { get; private set; } = true;

    [BindProperty]
    public string? LocalPart { get; set; } = "_";

    [BindProperty]
    public string? PubKey { get; set; }

    [BindProperty]
    public string? StrikeHandle { get; set; }

    [BindProperty]
    public string? OnchainKey { get; set; }

    [BindProperty]
    public string? LightningAddress { get; set; }

    [BindProperty]
    public bool StrikeFirst { get; set; } = true;

    [BindProperty]
    public string? Salt { get; set; }

    [BindProperty]
    public string? PayloadJson { get; set; }

    [BindProperty]
    public string? EventJson { get; set; }

    public string? Site { get; private set; }

    public PayoutTransparency? Chain { get; private set; }

    public PayoutDraft? Draft { get; private set; }

    public string? Error { get; private set; }

    public string? Message { get; private set; }

    public Task<IActionResult> OnGetAsync() => ShowAsync();

    public Task<IActionResult> OnPostKeyAsync() =>
        RunAsync(async (developer, ct) => await Setup.RegisterKeyAsync(developer, LocalPart, PubKey, HttpContext.TraceIdentifier, ct)
            ? "Your key is registered."
            : "Your new key is waiting for review, because it replaces a registered one.");

    public Task<IActionResult> OnPostDraftAsync() =>
        RunAsync(async (developer, ct) =>
        {
            Draft = await Setup.DraftAsync(developer, new PayoutDraftInput(StrikeHandle, OnchainKey, LightningAddress, StrikeFirst, Salt ?? ""), ct);
            return "Check the summary, then sign it with your Nostr signer.";
        });

    public Task<IActionResult> OnPostSubmitAsync() =>
        RunAsync(async (developer, ct) =>
        {
            var id = await Configs.SubmitAsync(developer, PayloadJson ?? "", EventJson ?? "", HttpContext.TraceIdentifier, ct);
            return $"Accepted and published to relays as {id[..16]}…. Keep the payload file you downloaded: the watch tool needs it.";
        });

    private async Task<IActionResult> RunAsync(Func<Guid, CancellationToken, Task<string>> step)
    {
        if (await DeveloperIdAsync() is not { } developer)
        {
            return NotFound();
        }

        if (HttpContext.RequestServices.GetService<PayoutConfigs>() is null)
        {
            return await ShowAsync();
        }

        try
        {
            Message = await step(developer, HttpContext.RequestAborted);
        }
        catch (PayoutConfigRejectedException ex)
        {
            Error = ex.Message;
        }

        return await ShowAsync();
    }

    private async Task<IActionResult> ShowAsync()
    {
        if (await DeveloperIdAsync() is not { } developer)
        {
            return NotFound();
        }

        if (HttpContext.RequestServices.GetService<PayoutConfigs>() is null)
        {
            Configured = false;
            return Page();
        }

        Site = await Setup.SiteAsync(developer, HttpContext.RequestAborted);
        Chain = await Configs.TransparencyAsync(developer, HttpContext.RequestAborted);
        return Page();
    }

    private async Task<Guid?> DeveloperIdAsync()
    {
        var account = Guid.TryParse(users.GetUserId(User), out var id) ? id : Guid.Empty;
        return (await titles.DeveloperAsync(account, HttpContext.RequestAborted))?.Id;
    }
}
