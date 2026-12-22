using System.Security.Cryptography;
using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Core.Monetary;
using Freeside.Core.Orders;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Orders;
using Freeside.Infrastructure.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Checkout;

/// <summary>What the buyer asks for at checkout.</summary>
/// <param name="OfferCents">Pay-what-you-want only, in the floor's unit (US cents or sats).</param>
/// <param name="AccountId">The signed-in buyer, or null for a guest, who gets a claim token.</param>
/// <param name="BuyerAddress">The buyer's IP address, used only for the geo lookup and never stored (#97).</param>
public sealed record CheckoutRequest(string DeveloperSlug, string TitleSlug, string UsState, string Zip, long? OfferCents, Guid? AccountId, System.Net.IPAddress? BuyerAddress = null);

/// <summary>A started checkout. <see cref="ClaimToken"/> is shown to a guest once and never stored.</summary>
public sealed record CheckoutStarted(Guid OrderId, string? ClaimToken);

/// <summary>Where to pay, as the rail reported it.</summary>
public sealed record CheckoutDestination(RailLayer Layer, string Destination, MilliSats Amount, DateTimeOffset? ExpiresAt);

/// <summary>What the checkout page shows. Has no rail names: the buyer sees failover only as a different QR (§4.2).</summary>
public sealed record CheckoutView(
    Guid OrderId,
    string TitleName,
    string DeveloperName,
    Money Usd,
    MilliSats Amount,
    OrderState State,
    bool NeedsReview,
    CheckoutDestination? OnChain,
    CheckoutDestination? Lightning)
{
    /// <summary>The earliest expiry of the open payment requests, from the rail (AGENTS.md §4.4).</summary>
    public DateTimeOffset? ExpiresAt => new[] { OnChain?.ExpiresAt, Lightning?.ExpiresAt }.Where(e => e is not null).Min();

    public string? PaymentUri => OnChain is null && Lightning is null
        ? null
        : Core.Payments.PaymentUri.For(OnChain?.Destination, OnChain?.Amount, Lightning?.Destination);
}

/// <summary>A checkout that can't go ahead. <see cref="Exception.Message"/> is safe to show the buyer.</summary>
public sealed class CheckoutRefusedException : Exception
{
    public CheckoutRefusedException()
    {
    }

    public CheckoutRefusedException(string message)
        : base(message)
    {
    }

    public CheckoutRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Checkout for one paid title (#91; project.md §4.5): checks the title is on sale and the buyer is
/// in the US (P5, declared state and ZIP; IP evidence is #97), locks the price at the rate source's
/// rate (§4.3), saves the order, then creates the payment requests with failover
/// (<see cref="CheckoutRails"/>). An order whose payment requests can't be made is closed as
/// refused, so nothing is left waiting. Free titles are claimed elsewhere (#90).
/// </summary>
public sealed partial class CheckoutService(
    FreesideDbContext db,
    OrderService orders,
    CheckoutRails rails,
    Fees.FeeStanding standing,
    IServiceProvider services,
    IOptionsMonitor<FeeOptions> fees,
    IOptionsMonitor<PaymentOptions> payments,
    TimeProvider time,
    ILogger<CheckoutService> logger)
{
    public async Task<CheckoutStarted> StartAsync(CheckoutRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!UsLocations.IsState(request.UsState) || !UsLocations.IsZip(request.Zip))
        {
            throw new CheckoutRefusedException("Freeside sells only to buyers in the US for now. Enter your US state and ZIP code.");
        }

        var locator = services.GetService(typeof(Geo.IGeoLocator)) as Geo.IGeoLocator ?? new Geo.NoGeoLocator();
        var geo = await locator.LocateAsync(request.BuyerAddress, cancellationToken).ConfigureAwait(false);
        var geoDecision = GeoRule.Decide(request.UsState, geo);
        if (geoDecision == GeoDecision.Refuse)
        {
            LogGeoRefused(logger, geo.Country!, geo.Source);
            throw new CheckoutRefusedException("Freeside sells only to buyers in the US for now, and your connection appears to be outside the US. If you're in the US, turn off any VPN and try again.");
        }

        if (request.AccountId is { } buyer)
        {
            // Per account, in the database so it holds across instances (#99; AGENTS.md §4.9).
            var holderId = EntitlementHolder.ForAccount(buyer).Id;
            var since = time.GetUtcNow() - TimeSpan.FromHours(1);
            var recent = await db.Orders.AsNoTracking()
                .CountAsync(o => o.HolderKind == HolderKind.Account && o.HolderId == holderId && o.CreatedAt >= since, cancellationToken)
                .ConfigureAwait(false);
            if (recent >= payments.CurrentValue.CheckoutsPerAccountPerHour)
            {
                Observability.RateLimitMetrics.Rejected("checkouts-per-account");
                throw new CheckoutRefusedException("You've started a lot of checkouts in the last hour. Finish or wait for one to expire, then try again later.");
            }
        }

        var item = await (
                from developer in db.Developers.AsNoTracking()
                join title in db.Titles.AsNoTracking() on developer.Id equals title.DeveloperId
                where developer.Slug == request.DeveloperSlug && title.Slug == request.TitleSlug
                select new { Developer = developer, Title = title })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (item is null || !item.Title.IsOnSale || item.Developer.Status != DeveloperStatus.Active || item.Title.Price is not { } price)
        {
            throw new CheckoutRefusedException("This title isn't on sale right now.");
        }

        if (price.Kind == PriceKind.Free)
        {
            throw new CheckoutRefusedException("This title is free; it doesn't go through checkout.");
        }

        var rateSource = services.GetService<IRateSource>();
        var plans = services.GetService<IPayoutPlanSource>();
        if (rateSource is null || plans is null)
        {
            LogNotConfigured(logger, rateSource is null ? "rate source" : "payout plan source");
            throw new CheckoutRefusedException("Checkout isn't available right now.");
        }

        ExchangeRate rate;
        try
        {
            rate = await rateSource.GetUsdRateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RateUnavailableException)
        {
            LogNoRate(logger);
            throw new CheckoutRefusedException("We can't get a bitcoin price right now. Please try again in a few minutes.");
        }

        PriceQuote quote;
        try
        {
            var offer = price.Kind == PriceKind.PayWhatYouWant && request.OfferCents is { } value
                ? new PriceAmount(price.Unit!.Value, value)
                : (PriceAmount?)null;
            quote = PricingRules.Quote(price, offer, rate);
        }
        catch (Exception ex) when (ex is PriceRejectedException or ArgumentException)
        {
            throw new CheckoutRefusedException("That price isn't allowed for this title.", ex);
        }

        var plan = await plans.GetAsync(item.Developer.Id, cancellationToken).ConfigureAwait(false);
        if (plan is null)
        {
            throw new CheckoutRefusedException("This developer can't take payments right now.");
        }

        string? claimToken = null;
        EntitlementHolder holder;
        if (request.AccountId is { } accountId)
        {
            holder = EntitlementHolder.ForAccount(accountId);
        }
        else
        {
            claimToken = ClaimTokens.New();
            holder = EntitlementHolder.ForClaimTokenHash(ClaimTokens.Hash(claimToken));
        }

        // §4.5 step 1: a developer without a mandate sells against pool plus grace, so the fee is held
        // now. One with a mandate is never refused for balance reasons (P7).
        var reserveFee = !await standing.HasMandateAsync(item.Developer.Id, cancellationToken).ConfigureAwait(false);
        var correlationId = "checkout-" + Guid.NewGuid().ToString("N");
        using var correlation = Observability.Correlation.Begin(logger, correlationId);
        var (order, lines) = Order.Create(
            Guid.NewGuid(), item.Developer.Id, holder, [(item.Title.Id, quote)], fees.CurrentValue.RevenueShareBps,
            reserveFee, request.UsState, request.Zip, correlationId, time.GetUtcNow());
        order.RecordGeoEvidence(geo);
        if (geoDecision == GeoDecision.AcceptStateDiffers)
        {
            LogStateDiffers(logger, order.Id, request.UsState, geo.Region!);
        }
        try
        {
            await orders.CreateAsync(
                order,
                lines,
                reserveFee ? ct => standing.RequireRoomAsync(order.DeveloperId, order.FeeMinor, ct) : null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Fees.FeeAllowanceExceededException ex)
        {
            await standing.ReviewAsync(order.DeveloperId, correlationId, CancellationToken.None).ConfigureAwait(false);
            throw new CheckoutRefusedException("This developer can't take new sales right now. Please try again later.", ex);
        }

        try
        {
            await rails.CreateAsync(plan, quote.Usd, quote.Amount, order.Ref, correlationId, cancellationToken).ConfigureAwait(false);
        }
        catch (NoHealthyRailException)
        {
            await orders.RefuseCheckoutAsync(order.Id, "no-rail", CancellationToken.None).ConfigureAwait(false);
            throw new CheckoutRefusedException("This developer can't take payments right now. Please try again later.");
        }

        return new CheckoutStarted(order.Id, claimToken);
    }

    /// <summary>The checkout page's data, or null for an unknown order.</summary>
    public async Task<CheckoutView?> ViewAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return null;
        }

        var names = await (
                from line in db.OrderLines.AsNoTracking()
                join title in db.Titles.AsNoTracking() on line.TitleId equals title.Id
                join developer in db.Developers.AsNoTracking() on title.DeveloperId equals developer.Id
                where line.OrderId == orderId
                select new { Title = title.Name, Developer = developer.DisplayName })
            .FirstAsync(cancellationToken).ConfigureAwait(false);

        var invoices = await db.RailInvoices.AsNoTracking()
            .Where(r => r.OrderRef == order.Ref && r.Destination != null)
            .OrderByDescending(r => r.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        CheckoutDestination? Of(RailLayer layer) => invoices
            .Where(r => Layer(r.Rail) == layer)
            .Select(r => new CheckoutDestination(layer, r.Destination!, r.Amount, r.ExpiresAt))
            .FirstOrDefault();

        return new CheckoutView(order.Id, names.Title, names.Developer, order.Usd, order.Amount, order.State, order.NeedsReview,
            Of(RailLayer.OnChain), Of(RailLayer.Lightning));
    }

    private RailLayer? Layer(string rail) =>
        services.GetServices<IPaymentRail>().FirstOrDefault(r => r.Id.Value == rail)?.Layer;

    [LoggerMessage(Level = LogLevel.Error, Message = "Checkout refused: no {Missing} is configured.")]
    private static partial void LogNotConfigured(ILogger logger, string missing);

    [LoggerMessage(Level = LogLevel.Error, Message = "Checkout refused: the rate source failed.")]
    private static partial void LogNoRate(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Checkout refused: the buyer's address maps to {Country} ({Source}).")]
    private static partial void LogGeoRefused(ILogger logger, string country, string source);

    [LoggerMessage(Level = LogLevel.Information, Message = "Order {OrderId}: declared state {Declared}, address maps to {Located}. Accepted; recorded for tax review.")]
    private static partial void LogStateDiffers(ILogger logger, Guid orderId, string declared, string located);
}

/// <summary>Guest claim tokens (AGENTS.md §5.1): 256 bits, stored only as their SHA-256.</summary>
public static class ClaimTokens
{
    /// <summary>A new claim code: 256 random bits, base64url (AGENTS.md §5.1).</summary>
    public static string New() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));
    }
}
