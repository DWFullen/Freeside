using Freeside.Infrastructure.Accounts;
using Microsoft.AspNetCore.Identity;

namespace Freeside.Web.Accounts;

/// <summary>
/// The standing prompt (#82; project.md §3.3): a signed-in account with a single authenticator
/// sees a link to add a second on every page until it does. One lookup per request.
/// </summary>
public sealed class AuthenticatorPrompt(UserManager<FreesideUser> users, IHttpContextAccessor http)
{
    private bool? _show;

    public async Task<bool> ShowAsync()
    {
        if (_show is { } known)
        {
            return known;
        }

        var principal = http.HttpContext?.User;
        _show = false;
        if (principal?.Identity?.IsAuthenticated == true && await users.GetUserAsync(principal) is { } user)
        {
            var count = (await users.GetPasskeysAsync(user)).Count + (user.Email is null ? 0 : 1);
            _show = count == 1;
        }

        return _show.Value;
    }
}
