using System.Security.Cryptography;
using Freeside.Core.Orders;
using Freeside.Infrastructure.Library;
using Microsoft.AspNetCore.DataProtection;

namespace Freeside.Web.Library;

/// <summary>
/// The claim codes a guest has opened in this browser (#100), kept as their hashes in an
/// encrypted, HttpOnly cookie scoped to <c>/library</c>. The codes themselves are never stored.
/// </summary>
internal static class GuestLibraryCookie
{
    public const string Name = "freeside-library";
    public const string Path = "/library";

    private const string _purpose = "Freeside.Library.Claims.v1";
    private static readonly TimeSpan _lifetime = TimeSpan.FromDays(30);

    public static IReadOnlyList<EntitlementHolder> Get(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(Name, out var value) || string.IsNullOrEmpty(value))
        {
            return [];
        }

        try
        {
            return [.. Protector(context).Unprotect(value)
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Take(LibraryService.MaxHolders)
                .Select(EntitlementHolder.ForClaimTokenHash)];
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return [];
        }
    }

    public static void Add(HttpContext context, EntitlementHolder holder)
    {
        var holders = Get(context).Where(h => h != holder).Prepend(holder).Take(LibraryService.MaxHolders);
        context.Response.Cookies.Append(Name, Protector(context).Protect(string.Join(',', holders.Select(h => h.Id)), _lifetime), new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = Path,
            MaxAge = _lifetime,
            IsEssential = true,
        });
    }

    public static void Clear(HttpContext context) => context.Response.Cookies.Delete(Name, new CookieOptions { Path = Path });

    private static ITimeLimitedDataProtector Protector(HttpContext context) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(_purpose).ToTimeLimitedDataProtector();
}
