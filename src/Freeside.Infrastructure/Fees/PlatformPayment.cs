using Freeside.Core.Catalog;
using Freeside.Core.Monetary;
using Freeside.Core.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Fees;

/// <summary>What a developer pays the platform for: its own revenue, never a sale (project.md P1).</summary>
public enum PlatformPaymentPurpose
{
    /// <summary>The $100 listing fee for one title (D2, #110).</summary>
    ListingFee = 1,

    /// <summary>A prepaid-pool top-up (P2, #111).</summary>
    PoolTopUp = 2,
}

public enum PlatformPaymentState
{
    AwaitingPayment = 1,

    /// <summary>Paid and credited to the fee account.</summary>
    Paid = 2,

    /// <summary>Every payment request expired or was cancelled unpaid.</summary>
    Closed = 3,

    /// <summary>Something an operator must look at: a reversal, a second payment, or a rail asking for review (AGENTS.md invariant 15).</summary>
    Review = 4,
}

/// <summary>
/// A payment from a developer to the platform (#110, #111), made through the platform's own
/// payment requests. Its rail invoices carry <see cref="Ref"/> as their order reference, so the
/// payment pipeline re-fetches and reports them like any other (AGENTS.md §4.6).
/// </summary>
public sealed class PlatformPayment
{
    public const string RefPrefix = "platform-";
    public const int MaxReasonLength = 200;

    private PlatformPayment()
    {
        Rate = "";
        RateSource = "";
        CorrelationId = "";
    }

    internal PlatformPayment(Guid id, Guid developerId, PlatformPaymentPurpose purpose, Guid subjectId, PriceQuote quote, string correlationId, DateTimeOffset now)
    {
        Id = id;
        DeveloperId = developerId;
        Purpose = purpose;
        SubjectId = subjectId;
        UsdMinor = quote.Usd.MinorUnits;
        AmountMsat = quote.Amount.Value;
        Rate = quote.Rate.Rate;
        RateSource = quote.Rate.Source;
        RateAsOf = quote.Rate.AsOf;
        State = PlatformPaymentState.AwaitingPayment;
        CorrelationId = correlationId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public Guid Id { get; private set; }

    public Guid DeveloperId { get; private set; }

    public PlatformPaymentPurpose Purpose { get; private set; }

    /// <summary>The title for a listing fee; the payment itself for a top-up.</summary>
    public Guid SubjectId { get; private set; }

    public long UsdMinor { get; private set; }

    public long AmountMsat { get; private set; }

    /// <summary>The locked rate, a decimal string (AGENTS.md §4.3).</summary>
    public string Rate { get; private set; }

    public string RateSource { get; private set; }

    public DateTimeOffset RateAsOf { get; private set; }

    public PlatformPaymentState State { get; private set; }

    /// <summary>The rail invoice that paid it, <c>rail:externalId</c>.</summary>
    public string? PaidByInvoice { get; private set; }

    public string? ReviewReason { get; private set; }

    public string CorrelationId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public Money Usd => new(UsdMinor, Currency.Usd);

    public MilliSats Amount => new(AmountMsat);

    public string Ref => RefPrefix + Id.ToString("N");

    public static bool TryParseRef(string orderRef, out Guid id)
    {
        id = Guid.Empty;
        return orderRef is not null && orderRef.StartsWith(RefPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(orderRef[RefPrefix.Length..], "N", out id);
    }

    internal void MarkPaid(string invoiceKey, DateTimeOffset now)
    {
        State = PlatformPaymentState.Paid;
        PaidByInvoice = invoiceKey;
        UpdatedAt = now;
    }

    internal void Close(DateTimeOffset now)
    {
        State = PlatformPaymentState.Closed;
        UpdatedAt = now;
    }

    internal void SendToReview(string reason, DateTimeOffset now)
    {
        State = PlatformPaymentState.Review;
        ReviewReason = reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
        UpdatedAt = now;
    }
}

internal sealed class PlatformPaymentConfiguration : IEntityTypeConfiguration<PlatformPayment>
{
    public void Configure(EntityTypeBuilder<PlatformPayment> entity)
    {
        entity.ToTable("platform_payments", t =>
        {
            t.HasCheckConstraint("ck_platform_payments_purpose", "purpose IN ('ListingFee', 'PoolTopUp')");
            t.HasCheckConstraint("ck_platform_payments_state", "state IN ('AwaitingPayment', 'Paid', 'Closed', 'Review')");
            t.HasCheckConstraint("ck_platform_payments_amounts", "usd_minor >= 100 AND amount_msat > 0 AND amount_msat % 1000 = 0");
            t.HasCheckConstraint("ck_platform_payments_paid", "state <> 'Paid' OR paid_by_invoice IS NOT NULL");
        });
        entity.HasKey(p => p.Id);
        entity.Property(p => p.Id).ValueGeneratedNever();
        entity.Property(p => p.Purpose).HasConversion<string>().HasMaxLength(16);
        entity.Property(p => p.State).HasConversion<string>().HasMaxLength(16);
        entity.Property(p => p.Rate).HasMaxLength(40);
        entity.Property(p => p.RateSource).HasMaxLength(Core.Ledger.LedgerEntry.MaxNameLength);
        entity.Property(p => p.PaidByInvoice).HasMaxLength(Core.Orders.Order.MaxInvoiceKeyLength);
        entity.Property(p => p.ReviewReason).HasMaxLength(PlatformPayment.MaxReasonLength);
        entity.Property(p => p.CorrelationId).HasMaxLength(Core.Orders.Order.MaxCorrelationIdLength);
        entity.Ignore(p => p.Usd);
        entity.Ignore(p => p.Amount);
        entity.Ignore(p => p.Ref);
        entity.HasIndex(p => new { p.DeveloperId, p.CreatedAt }).HasDatabaseName("ix_platform_payments_developer_id_created_at");

        // One listing fee per title is ever paid; a second attempt can't be credited twice.
        entity.HasIndex(p => new { p.Purpose, p.SubjectId }).IsUnique().HasFilter("state = 'Paid'").HasDatabaseName("ux_platform_payments_paid_subject");
        entity.HasOne<Developer>().WithMany().HasForeignKey(p => p.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}
