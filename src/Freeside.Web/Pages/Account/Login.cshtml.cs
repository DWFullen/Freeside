using Freeside.Infrastructure.Accounts;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Account;

/// <summary>Sign in with an email link or a passkey (project.md §3.3).</summary>
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
public sealed class LoginModel(LoginLinkService links, SignInManager<FreesideUser> signIn, AccountNotices notices) : PageModel
{
    [BindProperty]
    public string? Email { get; set; }

    [BindProperty]
    public string? CredentialJson { get; set; }

    public string? Error { get; private set; }

    public void OnGet()
    {
    }

    /// <summary>
    /// The same redirect for every valid address, whether or not it has an account and whether or
    /// not its per-address limit was reached, so the response reveals nothing.
    /// </summary>
    public async Task<IActionResult> OnPostEmailAsync(CancellationToken cancellationToken)
    {
        var email = Email?.Trim();
        if (!LoginLinkService.IsValidEmail(email))
        {
            Error = "Enter one email address.";
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Page();
        }

        await links.RequestAsync(email!, cancellationToken);
        return RedirectToPage("/Account/LoginSent");
    }

    public async Task<IActionResult> OnPostPasskeyOptionsAsync()
    {
        // No user: the browser offers any discoverable passkey it holds for this site.
        var options = await signIn.MakePasskeyRequestOptionsAsync(user: null);
        return Content(options, "application/json");
    }

    public async Task<IActionResult> OnPostPasskeyAsync()
    {
        if (!string.IsNullOrEmpty(CredentialJson))
        {
            try
            {
                // What PasskeySignInAsync does, kept in the open so the account is known and its
                // email hears about the sign-in (project.md §3.3, QRLJacking; #82).
                var assertion = await signIn.PerformPasskeyAssertionAsync(CredentialJson);
                if (assertion.Succeeded
                    && (await signIn.UserManager.AddOrUpdatePasskeyAsync(assertion.User, assertion.Passkey)).Succeeded
                    && await signIn.CanSignInAsync(assertion.User))
                {
                    await signIn.SignInAsync(assertion.User, isPersistent: false, authenticationMethod: "passkey");
                    await notices.NotifyAsync(assertion.User.Email, AccountEvent.SignedInWithPasskey, HttpContext.RequestAborted);
                    return LocalRedirect("/account");
                }
            }
            catch (InvalidOperationException)
            {
                // No ceremony in progress: the challenge cookie expired or was never set.
            }
        }

        Error = "That passkey didn't work. Try again, or use an email link.";
        Response.StatusCode = StatusCodes.Status400BadRequest;
        return Page();
    }
}
