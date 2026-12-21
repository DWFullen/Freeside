using Freeside.Core.Ledger;
using Freeside.Core.Monetary;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Freeside.Infrastructure.Payments;

internal sealed class RailInvoiceRecordConfiguration : IEntityTypeConfiguration<RailInvoiceRecord>
{
    public const string TableName = "rail_invoices";

    /// <summary>Room for a BOLT11 invoice with routing hints.</summary>
    public const int MaxDestinationLength = 4096;

    public void Configure(EntityTypeBuilder<RailInvoiceRecord> entity)
    {
        entity.ToTable(TableName, t =>
        {
            t.HasCheckConstraint("ck_rail_invoices_amount_msat", "amount_msat > 0");
            t.HasCheckConstraint(
                "ck_rail_invoices_state",
                "state IN ('AwaitingPayment', 'PaymentSeen', 'Confirming', 'Paid', 'PaidLate', 'ExpiredUnderpaid', 'Expired', 'Invalid', 'Cancelled')");
            t.HasCheckConstraint("ck_rail_invoices_review", "needs_review OR review_reason IS NULL");
        });

        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).UseIdentityAlwaysColumn();
        entity.Property(r => r.Rail).HasMaxLength(32);
        entity.Property(r => r.Account).HasMaxLength(LedgerEntry.MaxIdLength);
        entity.Property(r => r.ExternalId).HasMaxLength(LedgerEntry.MaxIdLength);
        entity.Property(r => r.OrderRef).HasMaxLength(LedgerEntry.MaxIdLength);
        entity.Property(r => r.State).HasConversion<string>().HasMaxLength(32);
        entity.Property(r => r.Amount)
            .HasConversion(new ValueConverter<MilliSats, long>(amount => amount.Value, value => new MilliSats(value)))
            .HasColumnName("amount_msat");
        entity.Property(r => r.Destination).HasMaxLength(MaxDestinationLength);
        entity.Property(r => r.ReviewReason).HasMaxLength(LedgerEntry.MaxNameLength);
        entity.Property(r => r.CorrelationId).HasMaxLength(LedgerEntry.MaxIdLength);
        entity.Property(r => r.CreatedAt).HasDefaultValueSql("now()");
        entity.Ignore(r => r.Ref);

        entity.HasIndex(r => new { r.Rail, r.ExternalId }).IsUnique().HasDatabaseName("ux_rail_invoices_rail_external_id");
        entity.HasIndex(r => r.OrderRef).HasDatabaseName("ix_rail_invoices_order_ref");
        entity.HasIndex(r => r.State).HasFilter("needs_review").HasDatabaseName("ix_rail_invoices_review");
    }
}
