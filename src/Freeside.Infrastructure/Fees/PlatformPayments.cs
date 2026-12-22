using Freeside.Core.Catalog;
using Freeside.Core.Fees;
using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Freeside.Core.Persistence;
using Freeside.Infrastructure.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Fees;

/// <summary>
/// The <c>Platform:Payments</c> section: where developers' payments to the platform go
/// (project.md §4.6). Never a developer's account (P1).
/// </summary>
public sealed class PlatformPaymentOptions
{
    public const string SectionName = "Platform:Payments";

    /// <summary>The platform's own BTCPay store (the fallback revenue store, ADR 0013). Must be in <c>Btcpay:Stores</c> so its webhooks verify.</summary>
    public string? OnchainStoreId { get; set; }

    /// <summary>PLACEHOLDER(strike-business): the platform's Strike Business handle for Lightning (§4.6, D8).</summary>
    public string? StrikeAccount { get; set; }

    public bool Any => !string.IsNullOrWhiteSpace(OnchainStoreId) || !string.IsNullOrWhiteSpace(StrikeAccount);
}

/// <summary>A payment to the platform that can't be started. The message is safe to show the developer.</summary>
public sealed class PlatformPaymentRefusedException : Exception
{
    public PlatformPaymentRefusedException()
    {
    }

    public PlatformPaymentRefusedException(string message)
        : base(message)
    {
    }

    public PlatformPaymentRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A payment request for the developer's pay page.</summary>
public sealed record PlatformPaymentDestination(RailLayer Layer, string Destination, MilliSats Amount, DateTimeOffset? ExpiresAt);

public sealed record PlatformPaymentView(PlatformPayment Payment, PlatformPaymentDestination? OnChain, PlatformPaymentDestination? Lightning)
{
    public DateTimeOffset? ExpiresAt => new[] { OnChain?.ExpiresAt, Lightning?.ExpiresAt }.Where(e => e is not null).Min();

    public string? PaymentUri => OnChain is null && Lightning is null
        ? null
        : Core.Payments.PaymentUri.For(OnChain?.Destination, OnChain?.Amount, Lightning?.Destination);
}

/// <summary>
/// Developers paying the platform (#110 listing fees, #111 top-ups): locks the USD amount at the
/// rate source's rate, then makes payment requests into the platform's own store and Strike
/// account. Settlement is reported by <see cref="PlatformPaymentObserver"/>, which credits the
/// fee account. The platform receives only its own revenue here (project.md P1).
/// </summary>
public sealed partial class PlatformPayments(
    FreesideDbContext db,
    IUnitOfWork unitOfWork,
    ILedgerWriter ledger,
    CheckoutRails rails,
    IServiceProvider services,
    IOptionsMonitor<PlatformPaymentOptions> options,
    TimeProvider time,
    ILogger<PlatformPayments> logger)
{
    public const string SubjectType = "platform-payment";
    public const string PlatformPlanId = "platform";

    /// <summary>Top-ups are between $1 and $10,000.</summary>
    public static readonly Money MinTopUp = new(100, Currency.Usd);
    public static readonly Money MaxTopUp = new(1_000_000, Currency.Usd);

    /// <summary>Starts (or returns the open) listing-fee payment for a title (#110).</summary>
    public async Task<PlatformPayment> StartListingFeeAsync(Guid developerId, Guid titleId, string correlationId, CancellationToken cancellationToken = default)
    {
        if (!await db.Titles.AsNoTracking().AnyAsync(t => t.Id == titleId && t.DeveloperId == developerId, cancellationToken).ConfigureAwait(false))
        {
            throw new PlatformPaymentRefusedException("That title isn't yours.");
        }

        if (await ListingFeePaidAsync(titleId, cancellationToken).ConfigureAwait(false))
        {
            throw new PlatformPaymentRefusedException("This title's listing fee is already paid.");
        }

        // One open request per title, so reloading the page doesn't burn addresses (AGENTS.md §4.9).
        var now = time.GetUtcNow();
        var open = await db.PlatformPayments.AsNoTracking()
            .Where(p => p.Purpose == PlatformPaymentPurpose.ListingFee && p.SubjectId == titleId && p.State == PlatformPaymentState.AwaitingPayment)
            .OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (open is not null && await HasLiveInvoiceAsync(open, now, cancellationToken).ConfigureAwait(false))
        {
            return open;
        }

        return await StartAsync(developerId, PlatformPaymentPurpose.ListingFee, titleId, FeeAccounts.ListingFee, correlationId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a prepaid-pool top-up (#111).</summary>
    public Task<PlatformPayment> StartTopUpAsync(Guid developerId, Money usd, string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(usd);
        if (usd.Currency != Currency.Usd || usd.MinorUnits < MinTopUp.MinorUnits || usd.MinorUnits > MaxTopUp.MinorUnits)
        {
            throw new PlatformPaymentRefusedException($"A top-up is between {MinTopUp} and {MaxTopUp}.");
        }

        return StartAsync(developerId, PlatformPaymentPurpose.PoolTopUp, null, usd, correlationId, cancellationToken);
    }

    public Task<bool> ListingFeePaidAsync(Guid titleId, CancellationToken cancellationToken = default) =>
        db.PlatformPayments.AsNoTracking().AnyAsync(
            p => p.Purpose == PlatformPaymentPurpose.ListingFee && p.SubjectId == titleId && p.State == PlatformPaymentState.Paid, cancellationToken);

    /// <summary>A developer's payment and its open payment requests, or null when it isn't theirs.</summary>
    public async Task<PlatformPaymentView?> ViewAsync(Guid developerId, Guid paymentId, CancellationToken cancellationToken = default)
    {
        var payment = await db.PlatformPayments.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == paymentId && p.DeveloperId == developerId, cancellationToken).ConfigureAwait(false);
        if (payment is null)
        {
            return null;
        }

        var reference = payment.Ref;
        var invoices = await db.RailInvoices.AsNoTracking()
            .Where(r => r.OrderRef == reference && r.Destination != null)
            .OrderByDescending(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var layers = services.GetServices<IPaymentRail>().ToDictionary(r => r.Id.Value, r => r.Layer, StringComparer.Ordinal);
        PlatformPaymentDestination? Of(RailLayer layer) => invoices
            .Where(r => layers.TryGetValue(r.Rail, out var l) && l == layer)
            .Select(r => new PlatformPaymentDestination(layer, r.Destination!, r.Amount, r.ExpiresAt))
            .FirstOrDefault();
        return new PlatformPaymentView(payment, Of(RailLayer.OnChain), Of(RailLayer.Lightning));
    }

    private async Task<PlatformPayment> StartAsync(Guid developerId, PlatformPaymentPurpose purpose, Guid? subjectId, Money usd, string correlationId, CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        var rateSource = services.GetService<IRateSource>();
        if (!settings.Any || rateSource is null)
        {
            LogNotConfigured(logger);
            throw new PlatformPaymentRefusedException("Payments to Freeside aren't available right now.");
        }

        ExchangeRate rate;
        try
        {
            rate = await rateSource.GetUsdRateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RateUnavailableException ex)
        {
            throw new PlatformPaymentRefusedException("We can't get a bitcoin price right now. Please try again in a few minutes.", ex);
        }

        var id = Guid.NewGuid();
        var payment = new PlatformPayment(id, developerId, purpose, subjectId ?? id, PricingRules.QuoteUsd(usd, rate), correlationId, time.GetUtcNow());
        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                db.PlatformPayments.Add(payment);
                await ledger.AppendAsync(Entry(payment, "platform-payment.created", null, payment.State, "developer", null, "system", $"{purpose} {usd}"), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        var plan = new DeveloperRailPlan(
            PlatformPlanId,
            string.IsNullOrWhiteSpace(settings.OnchainStoreId) ? [] : [new RailChoice(RailId.BtcpayOnchain, settings.OnchainStoreId)],
            string.IsNullOrWhiteSpace(settings.StrikeAccount) ? [] : [new RailChoice(RailId.Strike, settings.StrikeAccount)]);
        try
        {
            await rails.CreateAsync(plan, payment.Usd, payment.Amount, payment.Ref, correlationId, cancellationToken).ConfigureAwait(false);
        }
        catch (NoHealthyRailException ex)
        {
            await CloseAsync(payment.Id, "no-rail", CancellationToken.None).ConfigureAwait(false);
            throw new PlatformPaymentRefusedException("Payments to Freeside aren't available right now. Please try again later.", ex);
        }

        return payment;
    }

    private async Task<bool> HasLiveInvoiceAsync(PlatformPayment payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var reference = payment.Ref;
        return await db.RailInvoices.AsNoTracking().AnyAsync(
            r => r.OrderRef == reference && r.State == PaymentState.AwaitingPayment && (r.ExpiresAt == null || r.ExpiresAt > now.AddMinutes(5)), cancellationToken).ConfigureAwait(false);
    }

    private Task CloseAsync(Guid id, string reason, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(
            async ct =>
            {
                var payment = await db.PlatformPayments.SingleAsync(p => p.Id == id, ct).ConfigureAwait(false);
                payment.Close(time.GetUtcNow());
                await ledger.AppendAsync(Entry(payment, "platform-payment.state", PlatformPaymentState.AwaitingPayment, payment.State, "developer", null, "system", reason), ct).ConfigureAwait(false);
            },
            cancellationToken);

    internal LedgerEntry Entry(PlatformPayment payment, string entryType, PlatformPaymentState? previous, PlatformPaymentState next, string source, string? sourceEventId, string actor, string? reason) => new()
    {
        OccurredAt = time.GetUtcNow(),
        EntryType = entryType,
        SubjectType = SubjectType,
        SubjectId = payment.Id.ToString("D"),
        PreviousState = previous?.ToString(),
        NextState = next.ToString(),
        Amount = payment.Amount,
        FiatAmount = payment.Usd,
        Source = source,
        SourceEventId = sourceEventId,
        Actor = actor,
        Reason = reason,
        CorrelationId = payment.CorrelationId,
    };

    [LoggerMessage(Level = LogLevel.Error, Message = "A payment to the platform was refused: Platform:Payments or the rate source isn't configured.")]
    private static partial void LogNotConfigured(ILogger logger);
}

/// <summary>
/// Moves platform payments with their rail invoices, inside the payment's own transaction
/// (project.md §4.5): the first paid invoice credits the fee account once; a second payment, a
/// reversal or a rail's review goes to review and is never credited automatically (invariant 15).
/// </summary>
public sealed partial class PlatformPaymentObserver(
    FreesideDbContext db,
    ILedgerWriter ledger,
    TimeProvider time,
    ILogger<PlatformPaymentObserver> logger) : IPaymentObserver
{
    public async Task OnPaymentChangedAsync(PaymentChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!PlatformPayment.TryParseRef(change.OrderRef, out var id))
        {
            return;
        }

        var payment = (await db.PlatformPayments.FromSql($"SELECT * FROM platform_payments WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault();
        if (payment is null)
        {
            return;
        }

        var now = time.GetUtcNow();
        var before = payment.State;
        var decision = change.Decision;
        string? creditType = null;
        if (decision.NeedsReview)
        {
            if (before != PlatformPaymentState.Review)
            {
                payment.SendToReview($"{change.InvoiceKey}: {decision.ReviewReason}", now);
            }
        }
        else if (decision.Target.IsPaid())
        {
            switch (before)
            {
                case PlatformPaymentState.AwaitingPayment or PlatformPaymentState.Closed
                    when payment.Purpose == PlatformPaymentPurpose.ListingFee && await OtherPaidAsync(payment, cancellationToken).ConfigureAwait(false):
                    // A late payment on an older request for a title whose fee another request already paid.
                    payment.SendToReview($"listing fee already paid; {change.InvoiceKey} is a second payment to refund to an address the developer gives", now);
                    break;
                case PlatformPaymentState.AwaitingPayment or PlatformPaymentState.Closed:
                    // A late payment after the request closed still counts: it's the developer's money for this.
                    payment.MarkPaid(change.InvoiceKey, now);
                    creditType = payment.Purpose == PlatformPaymentPurpose.ListingFee ? FeeEntries.ListingCredited : FeeEntries.PoolToppedUp;
                    break;
                case PlatformPaymentState.Paid when payment.PaidByInvoice != change.InvoiceKey:
                    payment.SendToReview($"second payment on {change.InvoiceKey}: refund it to an address the developer gives (AGENTS.md invariant 11)", now);
                    break;
            }
        }
        else if (decision.Target is PaymentState.Expired or PaymentState.Cancelled or PaymentState.ExpiredUnderpaid or PaymentState.Invalid
            && before == PlatformPaymentState.AwaitingPayment)
        {
            if (decision.Target is PaymentState.ExpiredUnderpaid or PaymentState.Invalid)
            {
                payment.SendToReview($"{change.InvoiceKey}: {decision.Target}", now);
            }
            else
            {
                var reference = payment.Ref;
                var stillOpen = await db.RailInvoices.AsNoTracking().AnyAsync(
                    r => r.OrderRef == reference && r.ExternalId != change.Invoice.ExternalId
                        && (r.State == PaymentState.AwaitingPayment || r.State == PaymentState.PaymentSeen || r.State == PaymentState.Confirming),
                    cancellationToken).ConfigureAwait(false);
                if (!stillOpen)
                {
                    payment.Close(now);
                }
            }
        }
        else if (before == PlatformPaymentState.Paid && payment.PaidByInvoice == change.InvoiceKey && decision.Target is PaymentState.Invalid)
        {
            // A reversal after the credit: never taken back automatically; an operator decides.
            payment.SendToReview($"{change.InvoiceKey} went from paid to {decision.Target}", now);
        }

        if (payment.State == before)
        {
            return;
        }

        if (payment.State == PlatformPaymentState.Review)
        {
            LogReview(logger, payment.Id, payment.ReviewReason!);
        }

        await ledger.AppendAsync(new LedgerEntry
        {
            OccurredAt = now,
            EntryType = "platform-payment.state",
            SubjectType = PlatformPayments.SubjectType,
            SubjectId = payment.Id.ToString("D"),
            PreviousState = before.ToString(),
            NextState = payment.State.ToString(),
            Amount = payment.Amount,
            FiatAmount = payment.Usd,
            Source = change.Source,
            SourceEventId = change.SourceEventId,
            Actor = "system",
            Reason = payment.ReviewReason,
            CorrelationId = payment.CorrelationId,
            IdempotencyKey = $"platform-payment:{payment.Id}:{payment.State}:{change.InvoiceKey}",
        }, cancellationToken).ConfigureAwait(false);

        if (creditType is not null)
        {
            // Credited at the request's locked USD amount (project.md §4.4, unit of account).
            var key = payment.Purpose == PlatformPaymentPurpose.ListingFee ? $"fee:listing:{payment.SubjectId}:credited" : $"fee:topup:{payment.Id}:credited";
            await ledger.AppendAsync(new LedgerEntry
            {
                OccurredAt = now,
                EntryType = creditType,
                SubjectType = FeeEntries.Subject,
                SubjectId = payment.DeveloperId.ToString("D"),
                FiatAmount = payment.Usd,
                Source = change.Source,
                SourceEventId = change.SourceEventId,
                Actor = "system",
                Reason = $"platform payment {payment.Id} ({change.InvoiceKey})",
                CorrelationId = payment.CorrelationId,
                IdempotencyKey = key,
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<bool> OtherPaidAsync(PlatformPayment payment, CancellationToken cancellationToken) =>
        db.PlatformPayments.AsNoTracking().AnyAsync(
            p => p.Id != payment.Id && p.Purpose == payment.Purpose && p.SubjectId == payment.SubjectId && p.State == PlatformPaymentState.Paid, cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Platform payment {PaymentId} sent to review: {Reason}.")]
    private static partial void LogReview(ILogger logger, Guid paymentId, string reason);
}
