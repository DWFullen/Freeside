using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Orders;

// No DELETE for the app role on any of these tables, and every foreign key is RESTRICT: an
// entitlement is revoked, never removed (project.md P3). Order lines and receipts are insert-only
// (AddOrders migration).

internal sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> entity)
    {
        entity.ToTable("orders", t =>
        {
            t.HasCheckConstraint("ck_orders_state", $"state IN ({OrderSql.Names<OrderState>()})");
            t.HasCheckConstraint("ck_orders_holder_kind", $"holder_kind IN ({OrderSql.Names<HolderKind>()})");
            t.HasCheckConstraint("ck_orders_fee_reservation", $"fee_reservation IN ({OrderSql.Names<FeeReservation>()})");
            t.HasCheckConstraint("ck_orders_amounts", "usd_minor >= 100 AND amount_msat > 0 AND amount_msat % 1000 = 0");
            t.HasCheckConstraint("ck_orders_fee", "fee_bps BETWEEN 0 AND 10000 AND fee_minor >= 0 AND fee_minor <= usd_minor");
            t.HasCheckConstraint("ck_orders_review", "needs_review OR review_reason IS NULL");
            t.HasCheckConstraint("ck_orders_buyer", "buyer_us_state ~ '^[A-Z]{2}$' AND buyer_zip ~ '^[0-9]{5}$'");
        });
        entity.HasKey(o => o.Id);
        entity.Property(o => o.Id).ValueGeneratedNever();
        entity.Property(o => o.HolderKind).HasConversion<string>().HasMaxLength(16);
        entity.Property(o => o.HolderId).HasMaxLength(64);
        entity.Property(o => o.State).HasConversion<string>().HasMaxLength(32);
        entity.Property(o => o.ReviewReason).HasMaxLength(Order.MaxReviewReasonLength);
        entity.Property(o => o.Rate).HasMaxLength(40);
        entity.Property(o => o.RateSource).HasMaxLength(LedgerEntry.MaxNameLength);
        entity.Property(o => o.FeeReservation).HasConversion<string>().HasMaxLength(16);
        entity.Property(o => o.BuyerUsState).HasMaxLength(2).IsFixedLength();
        entity.Property(o => o.BuyerZip).HasMaxLength(5).IsFixedLength();
        entity.Property(o => o.GeoCountry).HasMaxLength(2).IsFixedLength();
        entity.Property(o => o.GeoRegion).HasMaxLength(3);
        entity.Property(o => o.GeoSource).HasMaxLength(32);
        entity.Property(o => o.PaidByInvoice).HasMaxLength(Order.MaxInvoiceKeyLength);
        entity.Property(o => o.CorrelationId).HasMaxLength(Order.MaxCorrelationIdLength);
        entity.Ignore(o => o.Holder);
        entity.Ignore(o => o.Usd);
        entity.Ignore(o => o.Amount);
        entity.Ignore(o => o.Fee);
        entity.Ignore(o => o.Ref);

        entity.HasIndex(o => new { o.HolderKind, o.HolderId }).HasDatabaseName("ix_orders_holder");
        entity.HasIndex(o => new { o.DeveloperId, o.CreatedAt }).HasDatabaseName("ix_orders_developer_id_created_at");
        entity.HasIndex(o => o.State).HasFilter("needs_review").HasDatabaseName("ix_orders_review");
        entity.HasOne<Developer>().WithMany().HasForeignKey(o => o.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class OrderLineConfiguration : IEntityTypeConfiguration<OrderLine>
{
    public void Configure(EntityTypeBuilder<OrderLine> entity)
    {
        entity.ToTable("order_lines", t => t.HasCheckConstraint("ck_order_lines_amounts", "usd_minor >= 0 AND amount_msat >= 0"));
        entity.HasKey(l => l.Id);
        entity.Property(l => l.Id).ValueGeneratedNever();
        entity.Property(l => l.OrderId);
        entity.Property(l => l.TitleId);
        entity.Property(l => l.UsdMinor);
        entity.Property(l => l.AmountMsat);
        entity.Property(l => l.VersionScope).HasMaxLength(OrderLine.MaxVersionScopeLength);
        entity.HasIndex(l => new { l.OrderId, l.TitleId }).IsUnique().HasDatabaseName("ux_order_lines_order_id_title_id");
        entity.HasOne<Order>().WithMany().HasForeignKey(l => l.OrderId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Title>().WithMany().HasForeignKey(l => l.TitleId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class EntitlementConfiguration : IEntityTypeConfiguration<Entitlement>
{
    public void Configure(EntityTypeBuilder<Entitlement> entity)
    {
        entity.ToTable("entitlements", t =>
        {
            t.HasCheckConstraint("ck_entitlements_status", $"status IN ({OrderSql.Names<EntitlementStatus>()})");
            t.HasCheckConstraint("ck_entitlements_holder_kind", $"holder_kind IN ({OrderSql.Names<HolderKind>()})");

            // Bought (both set) or a free title's claim (neither).
            t.HasCheckConstraint("ck_entitlements_order_and_line", "(order_id IS NULL) = (order_line_id IS NULL)");
        });
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).ValueGeneratedNever();
        entity.Property(e => e.HolderKind).HasConversion<string>().HasMaxLength(16);
        entity.Property(e => e.HolderId).HasMaxLength(64);
        entity.Property(e => e.VersionScope).HasMaxLength(OrderLine.MaxVersionScopeLength);
        entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
        entity.Ignore(e => e.Holder);

        // One entitlement per order line, however many times a settlement is applied.
        entity.HasIndex(e => e.OrderLineId).IsUnique().HasDatabaseName("ux_entitlements_order_line_id");

        // A free title is claimed once per holder; claiming again finds the same entitlement.
        entity.HasIndex(e => new { e.HolderKind, e.HolderId, e.TitleId }, "ux_entitlements_free_claim").IsUnique()
            .HasFilter("order_id IS NULL").HasDatabaseName("ux_entitlements_free_claim");
        entity.Ignore(e => e.IsFreeClaim);
        entity.HasIndex(e => new { e.HolderKind, e.HolderId, e.TitleId }).HasDatabaseName("ix_entitlements_holder_title");
        entity.HasIndex(e => e.OrderId).HasDatabaseName("ix_entitlements_order_id");
        entity.HasOne<OrderLine>().WithOne().HasForeignKey<Entitlement>(e => e.OrderLineId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Order>().WithMany().HasForeignKey(e => e.OrderId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Title>().WithMany().HasForeignKey(e => e.TitleId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ReceiptConfiguration : IEntityTypeConfiguration<Receipt>
{
    public void Configure(EntityTypeBuilder<Receipt> entity)
    {
        entity.ToTable("receipts");
        entity.HasKey(r => r.Id);
        entity.Property(r => r.Id).ValueGeneratedNever();
        entity.Property(r => r.Payload).HasMaxLength(64_000);
        entity.Property(r => r.Jws).HasMaxLength(100_000);
        entity.Property(r => r.KeyId).HasMaxLength(64);
        entity.HasIndex(r => r.IssuedAt).HasFilter("jws IS NULL").HasDatabaseName("ix_receipts_unsigned");
        entity.HasIndex(r => r.OrderId).IsUnique().HasDatabaseName("ux_receipts_order_id");
        entity.HasOne<Order>().WithMany().HasForeignKey(r => r.OrderId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal static class OrderSql
{
    public static string Names<T>()
        where T : struct, Enum => string.Join(", ", Enum.GetNames<T>().Select(n => $"'{n}'"));
}
