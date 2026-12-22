using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Onboarding;
using Freeside.Infrastructure.Operations;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Freeside.Web.Pages.Operations;

/// <summary>
/// The operator console (#80): the human review queue. Only accounts listed in
/// <c>Operators:AccountIds</c> (configuration, never the database) that have a passkey get in;
/// anyone else gets a 404. Every answer needs a fresh passkey step-up and a reason, and goes to
/// the ledger with the operator's identity (AGENTS.md §4.4, invariant 15).
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(
    UserManager<FreesideUser> users,
    SignInManager<FreesideUser> signIn,
    PasskeyStepUp stepUp,
    OperatorReviews reviews,
    IOptionsMonitor<OperatorOptions> options) : PageModel
{
    public const string StepUpRequired = "Confirm with your passkey first. Every review answer needs it.";

    [BindProperty]
    public string? CredentialJson { get; set; }

    [BindProperty]
    public ReviewKind Kind { get; set; }

    [BindProperty]
    public string? Key { get; set; }

    [BindProperty]
    public ReviewAction ReviewAction { get; set; }

    [BindProperty]
    public string? Reason { get; set; }

    public IReadOnlyList<ReviewItem> Items { get; private set; } = [];

    public bool SteppedUp { get; private set; }

    public bool HasPasskey { get; private set; }

    public string? Error { get; private set; }

    public string? Message { get; private set; }

    public async Task<IActionResult> OnGetAsync() =>
        await OperatorAsync() is null ? NotFound() : await ShowAsync();

    public async Task<IActionResult> OnPostStepUpOptionsAsync() =>
        await OperatorAsync() is { } user && HasPasskey
            ? Content(await PasskeyStepUp.OptionsAsync(signIn, user), "application/json")
            : NotFound();

    public async Task<IActionResult> OnPostStepUpAsync()
    {
        if (await OperatorAsync() is not { } user || !HasPasskey)
        {
            return NotFound();
        }

        if (await stepUp.CompleteAsync(HttpContext, signIn, users, user, CredentialJson))
        {
            return RedirectToPage();
        }

        Error = "That passkey didn't confirm. Try again.";
        return await ShowAsync();
    }

    public async Task<IActionResult> OnPostResolveAsync()
    {
        if (await OperatorAsync() is not { } user || !HasPasskey)
        {
            return NotFound();
        }

        if (!stepUp.IsFresh(HttpContext, user.Id))
        {
            Error = StepUpRequired;
            return await ShowAsync();
        }

        try
        {
            await reviews.ResolveAsync(Kind, Key ?? "", ReviewAction, OperatorId(user.Id), Reason ?? "", HttpContext.RequestAborted);
            Message = $"{ReviewAction} recorded.";
        }
        catch (Exception ex) when (ex is ReviewRefusedException or ApplicationRefusedException or InvalidOperationException)
        {
            Error = ex.Message;
        }

        return await ShowAsync();
    }

    /// <summary>The actor written to the ledger for an operator's answer.</summary>
    public static string OperatorId(Guid accountId) => "operator:" + accountId.ToString("D");

    private async Task<FreesideUser?> OperatorAsync()
    {
        if (await users.GetUserAsync(User) is not { } user || !options.CurrentValue.IsOperator(user.Id))
        {
            return null;
        }

        HasPasskey = (await users.GetPasskeysAsync(user)).Count > 0;
        SteppedUp = stepUp.IsFresh(HttpContext, user.Id);
        return user;
    }

    private async Task<IActionResult> ShowAsync()
    {
        if (HasPasskey)
        {
            Items = await reviews.ListAsync(HttpContext.RequestAborted);
        }

        return Page();
    }
}
