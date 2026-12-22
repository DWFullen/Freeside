using System.Security.Claims;
using Freeside.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Web.Catalog;

/// <summary>
/// The age gate (#73; D15, content-standards.md §5.2): one self-attestation that the viewer is an
/// adult, with no ID documents. A signed-in account keeps it on the account; a guest keeps it in an
/// encrypted cookie for a year. Mature store pages and listings ask for it; adult titles are held.
/// </summary>
public sealed class AgeGate(FreesideDbContext db, IDataProtectionProvider dataProtection, TimeProvider time)
{
    public const string CookieName = "Freeside.Age";
    public const string PagePath = "/age";

    private static readonly TimeSpan _cookieLifetime = TimeSpan.FromDays(365);

    public async Task<bool> IsAttestedAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(CookieName, out var cached) && cached is bool known)
        {
            return known;
        }

        var attested = CookieAttested(context) || (await AccountAttestedAsync(context).ConfigureAwait(false));
        context.Items[CookieName] = attested;
        return attested;
    }

    public async Task AttestAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = time.GetUtcNow();
        if (AccountId(context) is { } account)
        {
            await db.Users.Where(u => u.Id == account && u.AgeAttestedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.AgeAttestedAt, now), context.RequestAborted).ConfigureAwait(false);
        }

        context.Response.Cookies.Append(CookieName, Protector().Protect("adult", _cookieLifetime), new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            MaxAge = _cookieLifetime,
            Path = "/",
        });
        context.Items[CookieName] = true;
    }

    /// <summary>The gate page, coming back to <paramref name="returnPath"/> afterwards.</summary>
    public static string GatePath(string returnPath) => $"{PagePath}?returnUrl={Uri.EscapeDataString(returnPath)}";

    private bool CookieAttested(HttpContext context)
    {
        if (context.Request.Cookies[CookieName] is not { Length: > 0 } value)
        {
            return false;
        }

        try
        {
            return Protector().Unprotect(value) == "adult";
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private async Task<bool> AccountAttestedAsync(HttpContext context) =>
        AccountId(context) is { } account
        && await db.Users.AsNoTracking().AnyAsync(u => u.Id == account && u.AgeAttestedAt != null, context.RequestAborted).ConfigureAwait(false);

    private static Guid? AccountId(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true && Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private ITimeLimitedDataProtector Protector() => dataProtection.CreateProtector("Freeside.AgeGate.v1").ToTimeLimitedDataProtector();
}
