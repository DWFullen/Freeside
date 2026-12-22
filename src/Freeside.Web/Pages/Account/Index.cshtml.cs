using System.Buffers.Text;
using Freeside.Infrastructure.Accounts;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Account;

/// <summary>
/// The signed-in account (#82; project.md §3.3): its authenticators (email and passkeys), with the
/// last one protected, a standing prompt while there's only one, and sign out. Changes to them are
/// emailed to the account's address.
/// </summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
public sealed class IndexModel(
    UserManager<FreesideUser> users,
    SignInManager<FreesideUser> signIn,
    Freeside.Infrastructure.Catalog.TitleManagement titles,
    LoginLinkService links,
    AccountNotices notices,
    TimeProvider time) : PageModel
{
    private const int _maxPasskeys = 10;

    [BindProperty]
    public string? CredentialJson { get; set; }

    [BindProperty]
    public string? PasskeyId { get; set; }

    [BindProperty]
    public string? NewEmail { get; set; }

    /// <summary>Set after an add-email link was sent.</summary>
    public string? Notice { get; private set; }

    public string? Email { get; private set; }

    /// <summary>The account's ID. Not a secret; an operator copies it into <c>OPERATOR_ACCOUNT_IDS_&lt;ENV&gt;</c>.</summary>
    public Guid AccountId { get; private set; }

    public IReadOnlyList<UserPasskeyInfo> Passkeys { get; private set; } = [];

    /// <summary>Developers need a passkey for payout changes (P4, #75).</summary>
    public bool IsDeveloper { get; private set; }

    /// <summary>Only while another way to sign in would remain, and never a developer's last passkey.</summary>
    public bool CanRemovePasskeys => Passkeys.Count > 1 || (Email is not null && !IsDeveloper);

    /// <summary>
    /// Only with a passkey left to sign in with, and never for a developer, whose notices
    /// (debits, refunds, payout changes) go to email.
    /// </summary>
    public bool CanRemoveEmail => Email is not null && Passkeys.Count > 0 && !IsDeveloper;

    /// <summary>One way in and no recovery if it's lost: the page asks for a second (§3.3).</summary>
    public bool SingleAuthenticator => Passkeys.Count + (Email is null ? 0 : 1) == 1;

    public string? Error { get; private set; }

    public static string EncodeId(byte[] credentialId) => Base64Url.EncodeToString(credentialId);

    public async Task<IActionResult> OnGetAsync() =>
        await LoadAsync() is null ? Challenge() : Page();

    public async Task<IActionResult> OnPostPasskeyCreationOptionsAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return Challenge();
        }

        // The user handle is the internal ID, so the authenticator learns nothing else about the account.
        var name = user.Email ?? "Freeside account";
        var options = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = user.Id.ToString(),
            Name = name,
            DisplayName = name,
        });
        return Content(options, "application/json");
    }

    public async Task<IActionResult> OnPostAddPasskeyAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return Challenge();
        }

        if (Passkeys.Count >= _maxPasskeys)
        {
            return Fail($"An account can have up to {_maxPasskeys} passkeys. Remove one first.");
        }

        if (string.IsNullOrEmpty(CredentialJson))
        {
            return Fail("No passkey was received. Try again.");
        }

        PasskeyAttestationResult attestation;
        try
        {
            attestation = await signIn.PerformPasskeyAttestationAsync(CredentialJson);
        }
        catch (InvalidOperationException)
        {
            return Fail("The passkey request expired. Try again.");
        }

        if (!attestation.Succeeded || attestation.UserEntity.Id != user.Id.ToString())
        {
            return Fail("That passkey couldn't be added. Try again.");
        }

        var passkey = attestation.Passkey;
        passkey.Name = $"Passkey added {time.GetUtcNow():yyyy-MM-dd}";
        var result = await users.AddOrUpdatePasskeyAsync(user, passkey);
        if (!result.Succeeded)
        {
            return Fail("That passkey couldn't be saved. Try again.");
        }

        await notices.NotifyAsync(user.Email, AccountEvent.PasskeyAdded, HttpContext.RequestAborted);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemovePasskeyAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return Challenge();
        }

        if (!CanRemovePasskeys)
        {
            return Fail(IsDeveloper ? "Developers need a passkey, so your last one can't be removed. Add another first." : "This is your only way to sign in, so it can't be removed.");
        }

        byte[] id;
        try
        {
            id = Base64Url.DecodeFromChars(PasskeyId ?? "");
        }
        catch (FormatException)
        {
            return Fail("Unknown passkey.");
        }

        var result = await users.RemovePasskeyAsync(user, id);
        if (!result.Succeeded)
        {
            return Fail("Unknown passkey.");
        }

        await notices.NotifyAsync(user.Email, AccountEvent.PasskeyRemoved, HttpContext.RequestAborted);
        return RedirectToPage();
    }

    /// <summary>
    /// Adds an email, or replaces the current one, once the new address confirms a link (#82). The
    /// page says the same thing whether or not the address is free, so it can't be used to find
    /// out who has an account.
    /// </summary>
    public async Task<IActionResult> OnPostAddEmailAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return Challenge();
        }

        var email = NewEmail?.Trim();
        if (!LoginLinkService.IsValidEmail(email))
        {
            return Fail("Enter one email address.");
        }

        await links.RequestAddEmailAsync(user.Id, email!, HttpContext.RequestAborted);
        Notice = $"We sent a link to {email}. Open it while signed in here to add the address.";
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveEmailAsync()
    {
        if (await LoadAsync() is not { } user)
        {
            return Challenge();
        }

        if (!CanRemoveEmail)
        {
            return Fail(IsDeveloper
                ? "Developers need an email for notices, so it can't be removed. Replace it with another address instead."
                : "Add a passkey first: without one you couldn't sign in.");
        }

        var previous = user.Email;
        user.Email = null;
        user.NormalizedEmail = null;
        user.EmailConfirmed = false;
        if (!(await users.UpdateAsync(user)).Succeeded)
        {
            return Fail("The address couldn't be removed. Try again.");
        }

        await notices.NotifyAsync(previous, AccountEvent.EmailRemoved, HttpContext.RequestAborted);
        await signIn.RefreshSignInAsync(user);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSignOutAsync()
    {
        await signIn.SignOutAsync();
        return LocalRedirect("/");
    }

    private async Task<FreesideUser?> LoadAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is not null)
        {
            Email = user.Email;
            AccountId = user.Id;
            Passkeys = [.. await users.GetPasskeysAsync(user)];
            IsDeveloper = await titles.DeveloperAsync(user.Id, HttpContext.RequestAborted) is not null;
        }

        return user;
    }

    private PageResult Fail(string message)
    {
        Error = message;
        Response.StatusCode = StatusCodes.Status400BadRequest;
        return Page();
    }
}
