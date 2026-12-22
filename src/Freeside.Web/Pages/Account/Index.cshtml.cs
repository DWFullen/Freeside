using System.Buffers.Text;
using Freeside.Infrastructure.Accounts;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Account;

/// <summary>The signed-in account: its email, its passkeys, and sign out.</summary>
[Authorize]
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
public sealed class IndexModel(UserManager<FreesideUser> users, SignInManager<FreesideUser> signIn, Freeside.Infrastructure.Catalog.TitleManagement titles, TimeProvider time) : PageModel
{
    private const int _maxPasskeys = 10;

    [BindProperty]
    public string? CredentialJson { get; set; }

    [BindProperty]
    public string? PasskeyId { get; set; }

    public string? Email { get; private set; }

    public IReadOnlyList<UserPasskeyInfo> Passkeys { get; private set; } = [];

    /// <summary>Developers need a passkey for payout changes (P4, #75).</summary>
    public bool IsDeveloper { get; private set; }

    /// <summary>Only while another way to sign in would remain, and never a developer's last passkey.</summary>
    public bool CanRemovePasskeys => Passkeys.Count > 1 || (Email is not null && !IsDeveloper);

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
        return result.Succeeded ? RedirectToPage() : Fail("That passkey couldn't be saved. Try again.");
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
        return result.Succeeded ? RedirectToPage() : Fail("Unknown passkey.");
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
