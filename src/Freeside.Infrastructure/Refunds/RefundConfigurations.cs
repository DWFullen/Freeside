using Freeside.Core.Catalog;
using Freeside.Core.Orders;
using Freeside.Core.Refunds;
using Freeside.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Refunds;

internal sealed class RefundRequestConfiguration : IEntityTypeConfiguration<RefundRequest>
{
    public void Configure(EntityTypeBuilder<RefundRequest> entity)
    {
        entity.ToTable("refund_requests", t =>
        {
            t.HasCheckConstraint("ck_refund_requests_status", $"status IN ({OrderSql.Names<RefundStatus>()})");
            t.HasCheckConstraint("ck_refund_requests_eligibility", $"eligibility IN ({OrderSql.Names<RefundEligibility>()})");
            t.HasCheckConstraint("ck_refund_requests_destination_kind", $"destination_kind IN ({OrderSql.Names<RefundDestinationKind>()})");
            t.HasCheckConstraint("ck_refund_requests_amounts", "amount_msat > 0 AND usd_minor >= 0 AND fee_minor >= 0");
        });
        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).ValueGeneratedNever();
        entity.Property(r => r.HolderKind).HasConversion<string>().HasMaxLength(16);
        entity.Property(r => r.HolderId).HasMaxLength(64);
        entity.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
        entity.Property(r => r.Eligibility).HasConversion<string>().HasMaxLength(16);
        entity.Property(r => r.DestinationKind).HasConversion<string>().HasMaxLength(24);
        entity.Property(r => r.Destination).HasMaxLength(RefundRequest.MaxDestinationLength);
        entity.Property(r => r.BuyerNote).HasMaxLength(RefundRequest.MaxNoteLength);
        entity.Ignore(r => r.IsOwed);
        entity.Ignore(r => r.IsOpen);

        // One live request per purchase; a declined one doesn't block asking again.
        entity.HasIndex(r => r.EntitlementId).IsUnique().HasFilter("status <> 'Declined'").HasDatabaseName("ux_refund_requests_entitlement_live");
        entity.HasIndex(r => new { r.DeveloperId, r.Status, r.DueAt }).HasDatabaseName("ix_refund_requests_developer_queue");
        entity.HasIndex(r => new { r.HolderKind, r.HolderId, r.RequestedAt }).HasDatabaseName("ix_refund_requests_holder");
        entity.HasOne<Order>().WithMany().HasForeignKey(r => r.OrderId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Entitlement>().WithMany().HasForeignKey(r => r.EntitlementId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Developer>().WithMany().HasForeignKey(r => r.DeveloperId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Title>().WithMany().HasForeignKey(r => r.TitleId).OnDelete(DeleteBehavior.Restrict);
    }
}
