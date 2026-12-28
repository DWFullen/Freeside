using Freeside.Core.Catalog;
using Freeside.Core.Media;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Media;

internal sealed class TitleMediaConfiguration : IEntityTypeConfiguration<TitleMedia>
{
    public void Configure(EntityTypeBuilder<TitleMedia> entity)
    {
        entity.ToTable("title_media", t =>
        {
            t.HasCheckConstraint("ck_title_media_kind", "kind IN ('Cover', 'Screenshot')");
            t.HasCheckConstraint("ck_title_media_state", "state IN ('Scanning', 'Published', 'Rejected', 'Removed')");
            t.HasCheckConstraint("ck_title_media_source_kind", "source_kind IN ('png', 'jpeg', 'webp')");
            t.HasCheckConstraint("ck_title_media_source_sha256", "source_sha256 ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_title_media_source_bytes", $"source_bytes > 0 AND source_bytes <= {TitleMedia.MaxSourceBytes}");
            t.HasCheckConstraint("ck_title_media_rejected", "(state = 'Rejected') = (reject_reason IS NOT NULL)");
            t.HasCheckConstraint("ck_title_media_violation", "NOT violation OR state = 'Rejected'");
            t.HasCheckConstraint(
                "ck_title_media_published",
                "(state IN ('Published', 'Removed')) = (sha256 IS NOT NULL) AND (sha256 IS NULL) = (thumb_sha256 IS NULL)"
                + " AND (sha256 IS NULL OR (sha256 ~ '^[0-9a-f]{64}$' AND thumb_sha256 ~ '^[0-9a-f]{64}$'"
                + " AND width > 0 AND height > 0 AND thumb_width > 0 AND thumb_height > 0))");
        });
        entity.HasKey(m => m.Id);
        entity.Property(m => m.Id).ValueGeneratedNever();
        entity.Property(m => m.Kind).HasConversion<string>().HasMaxLength(16);
        entity.Property(m => m.State).HasConversion<string>().HasMaxLength(16);
        entity.Property(m => m.AltText).HasMaxLength(TitleMedia.MaxAltTextLength);
        entity.Property(m => m.BlobName).HasMaxLength(64);
        entity.Property(m => m.SourceKind).HasMaxLength(8);
        entity.Property(m => m.SourceSha256).HasMaxLength(64);
        entity.Property(m => m.Sha256).HasMaxLength(64);
        entity.Property(m => m.ThumbSha256).HasMaxLength(64);
        entity.Property(m => m.RejectReason).HasMaxLength(TitleMedia.MaxReasonLength);

        entity.HasIndex(m => m.BlobName).IsUnique();
        entity.HasIndex(m => new { m.TitleId, m.State, m.Position });
        entity.HasIndex(m => new { m.State, m.UpdatedAt });
        entity.HasIndex(m => new { m.DeveloperId, m.UpdatedAt });

        // The serving lookup by content address.
        entity.HasIndex(m => m.Sha256).HasFilter("sha256 IS NOT NULL");
        entity.HasIndex(m => m.ThumbSha256).HasFilter("thumb_sha256 IS NOT NULL");

        // At most one published cover and one more on its way per title.
        entity.HasIndex(m => m.TitleId, "ux_title_media_cover_published").IsUnique().HasFilter("kind = 'Cover' AND state = 'Published'").HasDatabaseName("ux_title_media_cover_published");
        entity.HasIndex(m => m.TitleId, "ux_title_media_cover_scanning").IsUnique().HasFilter("kind = 'Cover' AND state = 'Scanning'").HasDatabaseName("ux_title_media_cover_scanning");

        entity.HasOne<Developer>().WithMany().HasForeignKey(m => m.DeveloperId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Title>().WithMany().HasForeignKey(m => m.TitleId).OnDelete(DeleteBehavior.Restrict);
    }
}
