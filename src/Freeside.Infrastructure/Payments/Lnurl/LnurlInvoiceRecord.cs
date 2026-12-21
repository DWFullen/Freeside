using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Payments.Lnurl;

/// <summary>
/// What the LUD-21 rail needs to re-fetch an invoice: its BOLT11, where to verify it, and when it
/// expires. Insert-only: written once when the invoice is made (#93).
/// </summary>
internal sealed class LnurlInvoiceRecord
{
    /// <summary>The BOLT11 payment hash, lowercase hex: the rail invoice's external ID.</summary>
    public string PaymentHash { get; set; } = "";

    /// <summary>The Lightning Address paid into.</summary>
    public string Account { get; set; } = "";

    public string Bolt11 { get; set; } = "";

    /// <summary>The LUD-21 <c>verify</c> URL the provider returned.</summary>
    public string VerifyUrl { get; set; } = "";

    public long AmountMsat { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class LnurlInvoiceRecordConfiguration : IEntityTypeConfiguration<LnurlInvoiceRecord>
{
    public void Configure(EntityTypeBuilder<LnurlInvoiceRecord> entity)
    {
        entity.ToTable("lnurl_invoices", t =>
        {
            t.HasCheckConstraint("ck_lnurl_invoices_payment_hash", "payment_hash ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_lnurl_invoices_amount_msat", "amount_msat > 0");
        });
        entity.HasKey(r => r.PaymentHash);
        entity.Property(r => r.PaymentHash).HasMaxLength(64).IsFixedLength();
        entity.Property(r => r.Account).HasMaxLength(320);
        entity.Property(r => r.Bolt11).HasMaxLength(4_000);
        entity.Property(r => r.VerifyUrl).HasMaxLength(2_000);
    }
}
