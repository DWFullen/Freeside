using Freeside.Infrastructure.Accounts;
using Freeside.Web.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Freeside.Web.Pages.Account;

/// <summary>
/// Where an email link lands. The GET only shows a button and never touches the link, so mail
/// scanners that follow links can't use it up; the POST uses it.
/// </summary>
[EnableRateLimiting(AuthenticationSetup.RateLimitPolicy)]
public sealed class ConfirmModel(
    LoginLinkService links,
    UserManager<FreesideUser> users,
    SignInManager<FreesideUser> signIn,
    AccountNotices notices,
    TimeProvider time) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Token { get; set; }

    public bool Failed { get; private set; }

    /// <summary>The link adds an address to an account (#82), rather than signing in.</summary>
    public bool AddsEmail { get; private set; }

    /// <summary>Why an add-email link wasn't used, when it wasn't.</summary>
    public string? AddError { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Failed = string.IsNullOrEmpty(Token);
        AddsEmail = !Failed && await links.AccountOfAsync(Token, cancellationToken) is not null;
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        // An add-email link works only for the account that asked, signed in, so a link mailed to
        // someone else can't attach their address to an attacker's account. Checked before the
        // link is used, so signing in and trying again still works.
        if (await links.AccountOfAsync(Token, cancellationToken) is { } owner
            && (await users.GetUserAsync(User))?.Id != owner)
        {
            AddsEmail = true;
            AddError = "Sign in to the account that asked to add this address, then open the link again.";
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        var link = await links.ConsumeAsync(Token, cancellationToken);
        if (link is null)
        {
            Failed = true;
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Page();
        }

        if (link.AccountId is { } accountId)
        {
            return await AddEmailAsync(accountId, link.Email);
        }

        var user = await users.FindByEmailAsync(link.Email) ?? await CreateAsync(link.Email);
        await signIn.SignInAsync(user, isPersistent: false);
        return LocalRedirect("/account");
    }

    private async Task<IActionResult> AddEmailAsync(Guid accountId, string email)
    {
        var user = await users.FindByIdAsync(accountId.ToString());
        var holder = await users.FindByEmailAsync(email);
        if (user is null || (holder is not null && holder.Id != user.Id))
        {
            AddsEmail = true;
            AddError = "That address already belongs to another Freeside account.";
            Response.StatusCode = StatusCodes.Status409Conflict;
            return Page();
        }

        var previous = user.Email;
        user.Email = email;
        user.NormalizedEmail = users.NormalizeEmail(email);
        user.EmailConfirmed = true;
        var result = await users.UpdateAsync(user);
        if (!result.Succeeded)
        {
            AddsEmail = true;
            AddError = "That address couldn't be saved. Try again.";
            Response.StatusCode = StatusCodes.Status409Conflict;
            return Page();
        }

        if (previous is not null && !string.Equals(previous, email, StringComparison.OrdinalIgnoreCase))
        {
            await notices.NotifyAsync(previous, AccountEvent.EmailRemoved, HttpContext.RequestAborted);
        }

        await notices.NotifyAsync(email, AccountEvent.EmailAdded, HttpContext.RequestAborted);
        await signIn.RefreshSignInAsync(user);
        return LocalRedirect("/account");
    }

    // A link for an address with no account creates one (project.md §3.3: any one authenticator can).
    private async Task<FreesideUser> CreateAsync(string email)
    {
        var id = Guid.CreateVersion7();
        var user = new FreesideUser
        {
            Id = id,
            UserName = id.ToString("N"),
            Email = email,
            EmailConfirmed = true,
            CreatedAt = time.GetUtcNow(),
        };
        var result = await users.CreateAsync(user);
        if (result.Succeeded)
        {
            return user;
        }

        // Another link for the same address created the account first.
        return await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"Could not create an account: {string.Join(", ", result.Errors.Select(e => e.Code))}.");
    }
}
