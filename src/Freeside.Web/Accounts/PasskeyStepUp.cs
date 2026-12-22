using System.Globalization;
using Freeside.Infrastructure.Accounts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;

namespace Freeside.Web.Accounts;

/// <summary>
/// Passkey step-up for payout changes (#86; project.md P4): the signed-in developer proves
/// presence with one of their own passkeys, and for five minutes after that a payout change is
/// allowed. The proof is a protected, HttpOnly, SameSite=Strict cookie bound to the account.
/// </summary>
public sealed class PasskeyStepUp(IDataProtectionProvider dataProtection, TimeProvider time)
{
    public const string CookieName = "__Host-Freeside.StepUp";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private const string _purpose = "Freeside.StepUp.v1";

    public static Task<string> OptionsAsync(SignInManager<FreesideUser> signIn, FreesideUser user)
    {
        ArgumentNullException.ThrowIfNull(signIn);

        // Only this account's passkeys are offered.
        return signIn.MakePasskeyRequestOptionsAsync(user);
    }

    /// <summary>Checks the assertion is from one of <paramref name="user"/>'s passkeys, then sets the step-up cookie.</summary>
    public async Task<bool> CompleteAsync(HttpContext context, SignInManager<FreesideUser> signIn, UserManager<FreesideUser> users, FreesideUser user, string? credentialJson)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(signIn);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrEmpty(credentialJson))
        {
            return false;
        }

        PasskeyAssertionResult<FreesideUser> result;
        try
        {
            result = await signIn.PerformPasskeyAssertionAsync(credentialJson);
        }
        catch (InvalidOperationException)
        {
            // No ceremony in progress: the challenge expired or was never started.
            return false;
        }

        if (!result.Succeeded || result.User.Id != user.Id)
        {
            return false;
        }

        // Keeps the signature counter current, as a sign-in would.
        await users.AddOrUpdatePasskeyAsync(user, result.Passkey);
        context.Response.Cookies.Append(CookieName, Mint(user.Id), new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            MaxAge = Lifetime,
            IsEssential = true,
        });
        return true;
    }

    public bool IsFresh(HttpContext context, Guid accountId)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.Cookies[CookieName] is not { Length: > 0 } value)
        {
            return false;
        }

        try
        {
            var text = Protector().Unprotect(value, out var expires);
            return expires > time.GetUtcNow() && string.Equals(text, accountId.ToString("N"), StringComparison.Ordinal);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The cookie value for <paramref name="accountId"/>, valid for <see cref="Lifetime"/>.</summary>
    public string Mint(Guid accountId) => Protector().Protect(accountId.ToString("N", CultureInfo.InvariantCulture), time.GetUtcNow() + Lifetime);

    private ITimeLimitedDataProtector Protector() => dataProtection.CreateProtector(_purpose).ToTimeLimitedDataProtector();
}
