using Freeside.Infrastructure.Accounts;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Account;

/// <summary>
/// Deleting your own buyer account (#127; docs/instructions/privacy.md §4). The owner proves
/// presence first: with a passkey (step-up), or, for an account with only an email, with a link
/// sent to that address. Developer accounts and accounts with a refund in progress can't be
/// deleted here.
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
public sealed class DeleteModel(
    UserManager<FreesideUser> users,
    SignInManager<FreesideUser> signIn,
    PasskeyStepUp stepUp,
    AccountDeletion deletion,
    AccountNotices notices,
    Microsoft.Extensions.Options.IOptions<AuthOptions> auth) : PageModel
{
    public const string Phrase = "delete my account";

    [BindProperty]
    public string? CredentialJson { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Token { get; set; }

    [BindProperty]
    public string? Confirm { get; set; }

    public DeletionBlocker Blocker { get; private set; }

    public bool HasPasskey { get; private set; }

    public bool HasEmail { get; private set; }

    /// <summary>The owner has proved presence: a fresh passkey step-up, or a valid emailed link.</summary>
    public bool Confirmed { get; private set; }

    public string? Notice { get; private set; }

    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync() =>
        await LoadAsync() is null ? Challenge() : Page();

    public async Task<IActionResult> OnPostStepUpOptionsAsync() =>
        await LoadAsync() is { } user && HasPasskey
            ? Content(await PasskeyStepUp.OptionsAsync(signIn, user), "application/json")
            : NotFound();

    public async Task<IActionResult> OnPostStepUpAsync()
    {
        if (await LoadAsync() is not { } user || !HasPasskey)
        {
            return NotFound();
        }

        if (await stepUp.CompleteAsync(HttpContext, signIn, users, user, CredentialJson))
        {
            return RedirectToPage();
        }

        Error = "That passkey didn't confirm. Try again.";
        return Page();
    }

    public async Task<IActionResult> OnPostSendLinkAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return Challenge();
        }

        if (HasPasskey || !HasEmail || Blocker != DeletionBlocker.None)
        {
            return RedirectToPage();
        }

        var link = new Uri(auth.Value.GetPublicOrigin(), $"/account/delete?token={Uri.EscapeDataString(deletion.CreateToken(user))}");
        await notices.NotifyAsync(user.Email, AccountEvent.DeletionRequested, link, HttpContext.RequestAborted);
        Notice = $"We sent a link to {user.Email}. Open it within 30 minutes to finish.";
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return Challenge();
        }

        if (!Confirmed)
        {
            Error = HasPasskey ? "Confirm with your passkey first." : "Open the link we emailed you first.";
            return Page();
        }

        if (!string.Equals(Confirm?.Trim(), Phrase, StringComparison.OrdinalIgnoreCase))
        {
            Error = $"Type \"{Phrase}\" to confirm.";
            return Page();
        }

        var email = user.Email;
        var blocker = await deletion.DeleteAsync(user.Id, HasPasskey ? "passkey" : "email link", HttpContext.RequestAborted);
        if (blocker != DeletionBlocker.None)
        {
            Blocker = blocker;
            return Page();
        }

        await notices.NotifyAsync(email, AccountEvent.AccountDeleted, HttpContext.RequestAborted);
        await signIn.SignOutAsync();
        Response.Cookies.Delete(PasskeyStepUp.CookieName);
        return RedirectToPage("/Account/Deleted");
    }

    private async Task<FreesideUser?> LoadAsync()
    {
        if (await users.GetUserAsync(User) is not { } user)
        {
            return null;
        }

        HasEmail = user.Email is not null;
        HasPasskey = (await users.GetPasskeysAsync(user)).Count > 0;
        Blocker = await deletion.CheckAsync(user.Id, HttpContext.RequestAborted);
        Confirmed = Blocker == DeletionBlocker.None && (HasPasskey
            ? stepUp.IsFresh(HttpContext, user.Id)
            : deletion.TokenIsFor(Token, user));
        return user;
    }
}
