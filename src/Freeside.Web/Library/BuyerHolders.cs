using System.Security.Claims;
using Freeside.Core.Orders;
using Freeside.Infrastructure.Library;

namespace Freeside.Web.Library;

/// <summary>Who the request owns through: the signed-in account and the browser's live claim codes (#98).</summary>
internal static class BuyerHolders
{
    public static Guid? AccountId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static Task<IReadOnlyList<EntitlementHolder>> ResolveAsync(HttpContext context) =>
        context.RequestServices.GetRequiredService<ClaimCodes>()
            .HoldersAsync(AccountId(context.User), GuestLibraryCookie.Get(context), context.RequestAborted);
}
