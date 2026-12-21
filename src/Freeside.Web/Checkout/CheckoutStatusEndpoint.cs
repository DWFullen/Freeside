using Freeside.Core.Orders;
using Freeside.Infrastructure.Checkout;
using Freeside.Web.Pages.Checkout;

namespace Freeside.Web.Checkout;

/// <summary>
/// <c>GET /checkout/status</c>: the state of this browser's checkout, read from the database. It
/// never asks the rail and never changes anything (AGENTS.md §2, invariant 2).
/// </summary>
internal static class CheckoutStatusEndpoint
{
    public static IEndpointRouteBuilder MapCheckoutStatus(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/checkout/status", async (HttpContext context, CheckoutService checkout) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (CheckoutCookie.Get(context) is not { } orderId || await checkout.ViewAsync(orderId, context.RequestAborted) is not { } view)
            {
                return Results.NotFound();
            }

            var final = view.State != OrderState.AwaitingPayment && view.State != OrderState.PaymentSeen && view.State != OrderState.Confirming;
            return Results.Json(new
            {
                state = view.State.ToString(),
                text = PayModel.Describe(view.State, view.NeedsReview),
                final,
                expiresAt = view.ExpiresAt,
            });
        });
        return endpoints;
    }
}
