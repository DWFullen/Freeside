using Freeside.Core.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Artifacts;

/// <summary>
/// One download URL handed out (#101): which entitlement, which build, when. Insert-only. Build
/// retention (#103) keeps every build an owner downloaded, and the per-entitlement rate limit
/// counts these rows. Holds no IP address or other buyer data (AGENTS.md §2, invariant 10).
/// </summary>
internal sealed class DownloadRecord
{
    public long Id { get; set; }

    public Guid EntitlementId { get; set; }

    public Guid BuildId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The sale's correlation ID (#122): the order's, or the free claim's.</summary>
    public string? CorrelationId { get; set; }
}

internal sealed class DownloadRecordConfiguration : IEntityTypeConfiguration<DownloadRecord>
{
    public void Configure(EntityTypeBuilder<DownloadRecord> entity)
    {
        entity.ToTable("downloads");
        entity.HasKey(d => d.Id);
        entity.Property(d => d.Id).UseIdentityAlwaysColumn();
        entity.HasOne<Entitlement>().WithMany().HasForeignKey(d => d.EntitlementId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Core.Catalog.Build>().WithMany().HasForeignKey(d => d.BuildId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(d => new { d.EntitlementId, d.CreatedAt }).HasDatabaseName("ix_downloads_entitlement_id_created_at");
        entity.HasIndex(d => d.BuildId).HasDatabaseName("ix_downloads_build_id");
        entity.Property(d => d.CorrelationId).HasMaxLength(Order.MaxCorrelationIdLength);
    }
}
