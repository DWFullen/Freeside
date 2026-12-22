using Microsoft.AspNetCore.Identity;

namespace Freeside.Infrastructure.Accounts;

/// <summary>
/// Identity's checks, except that an account may have no email (#82; project.md §3.3: a passkey
/// alone is an account). An email that is present must still be valid and unique.
/// </summary>
internal sealed class FreesideUserValidator(IdentityErrorDescriber errors) : UserValidator<FreesideUser>(errors)
{
    public override async Task<IdentityResult> ValidateAsync(UserManager<FreesideUser> manager, FreesideUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var result = await base.ValidateAsync(manager, user).ConfigureAwait(false);
        if (result.Succeeded || user.Email is not null)
        {
            return result;
        }

        var invalidEmail = Describer.InvalidEmail(null).Code;
        var remaining = result.Errors.Where(e => e.Code != invalidEmail).ToArray();
        return remaining.Length == 0 ? IdentityResult.Success : IdentityResult.Failed(remaining);
    }
}
