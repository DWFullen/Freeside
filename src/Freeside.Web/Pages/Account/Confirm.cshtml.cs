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
    TimeProvider time) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Token { get; set; }

    public bool Failed { get; private set; }

    public void OnGet() => Failed = string.IsNullOrEmpty(Token);

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        var email = await links.ConsumeAsync(Token, cancellationToken);
        if (email is null)
        {
            Failed = true;
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Page();
        }

        var user = await users.FindByEmailAsync(email) ?? await CreateAsync(email);
        await signIn.SignInAsync(user, isPersistent: false);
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
