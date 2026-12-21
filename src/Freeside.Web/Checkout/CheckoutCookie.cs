using Microsoft.AspNetCore.DataProtection;

namespace Freeside.Web.Checkout;

/// <summary>
/// Which order this browser is checking out. The order ID lives in an encrypted, HttpOnly cookie
/// scoped to <c>/checkout</c>, never in a URL, so it can't leak through <c>Referer</c> or history
/// (AGENTS.md §4.10), and only the browser that started the checkout sees it.
/// </summary>
internal static class CheckoutCookie
{
    public const string Name = "freeside-checkout";
    public const string Path = "/checkout";

    private const string _purpose = "Freeside.Checkout.Order.v1";
    private static readonly TimeSpan _lifetime = TimeSpan.FromHours(2);

    public static void Set(HttpContext context, Guid orderId)
    {
        var value = Protector(context).Protect(orderId.ToString("N"), _lifetime);
        context.Response.Cookies.Append(Name, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = Path,
            MaxAge = _lifetime,
            IsEssential = true,
        });
    }

    public static Guid? Get(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(Name, out var value) || string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return Guid.TryParseExact(Protector(context).Unprotect(value), "N", out var id) ? id : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static ITimeLimitedDataProtector Protector(HttpContext context) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(_purpose)
            .ToTimeLimitedDataProtector();
}
