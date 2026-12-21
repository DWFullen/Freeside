using Freeside.Core.Orders;
using Freeside.Infrastructure.Checkout;
using Freeside.Web.Checkout;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Freeside.Web.Pages.Checkout;

/// <summary>
/// Where the buyer pays (#91): one QR for both rails (unified BIP21), a wallet link, WebLN when
/// the browser has it, and live status with the rail's expiry. The order comes from the checkout
/// cookie, never the URL.
/// </summary>
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PayModel(CheckoutService checkout) : PageModel
{
    public CheckoutView? View { get; private set; }

    public string? Qr { get; private set; }

    public string? ClaimToken { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (CheckoutCookie.Get(HttpContext) is not { } orderId
            || await checkout.ViewAsync(orderId, HttpContext.RequestAborted) is not { } view)
        {
            return RedirectToPage("/Index");
        }

        View = view;
        ClaimToken = TempData[StartModel.ClaimTokenKey] as string;
        if (view.State == OrderState.AwaitingPayment && view.PaymentUri is { } uri)
        {
            Qr = QrSvg.Render(uri, "Payment QR code");
        }

        return Page();
    }

    public static string Describe(OrderState state, bool needsReview) => (state, needsReview) switch
    {
        (_, true) => "We're checking this payment by hand. You'll get the title as soon as it's confirmed.",
        (OrderState.AwaitingPayment, _) => "Waiting for payment.",
        (OrderState.PaymentSeen, _) => "Part of the payment arrived. Send the rest before the time runs out.",
        (OrderState.Confirming, _) => "Payment received. Waiting for a confirmation on the blockchain.",
        (OrderState.Paid, _) or (OrderState.PaidLate, _) => "Paid. It's in your library.",
        (OrderState.Expired, _) => "This payment request expired. Nothing was charged.",
        (OrderState.ExpiredUnderpaid, _) => "This payment request expired before the full amount arrived. The developer will refund what you sent.",
        (OrderState.CheckoutRefused, _) => "This checkout couldn't go ahead. Nothing was charged.",
        _ => "This checkout is closed.",
    };
}
