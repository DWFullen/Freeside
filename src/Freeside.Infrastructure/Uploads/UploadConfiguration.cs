using Freeside.Core.Catalog;
using Freeside.Core.Uploads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Uploads;

internal sealed class BuildUploadConfiguration : IEntityTypeConfiguration<BuildUpload>
{
    public void Configure(EntityTypeBuilder<BuildUpload> entity)
    {
        entity.ToTable("build_uploads", t =>
        {
            t.HasCheckConstraint("ck_build_uploads_state", "state IN ('Pending', 'Uploaded', 'Scanning', 'Verified', 'Promoted', 'Rejected')");
            t.HasCheckConstraint("ck_build_uploads_size", "declared_size > 0");
            t.HasCheckConstraint("ck_build_uploads_sha256", "sha256 IS NULL OR sha256 ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_build_uploads_rejected", "(state = 'Rejected') = (reject_reason IS NOT NULL)");
            t.HasCheckConstraint("ck_build_uploads_promoted", "(state = 'Promoted') = (build_id IS NOT NULL)");
            t.HasCheckConstraint("ck_build_uploads_violation", "NOT violation OR state = 'Rejected'");
            t.HasCheckConstraint("ck_build_uploads_verified", "state NOT IN ('Verified', 'Promoted') OR (scan_clean_at IS NOT NULL AND manifest_json IS NOT NULL AND sha256 IS NOT NULL)");
        });
        entity.HasKey(u => u.Id);
        entity.Property(u => u.Id).ValueGeneratedNever();
        entity.Property(u => u.Os).HasConversion<string>().HasMaxLength(16);
        entity.Property(u => u.State).HasConversion<string>().HasMaxLength(16);
        entity.Property(u => u.Version).HasMaxLength(Build.MaxVersionLength);
        entity.Property(u => u.FileName).HasMaxLength(Build.MaxFileNameLength);
        entity.Property(u => u.BlobName).HasMaxLength(64);
        entity.Property(u => u.Sha256).HasMaxLength(64);
        entity.Property(u => u.FileKind).HasMaxLength(32);
        entity.Property(u => u.RejectReason).HasMaxLength(BuildUpload.MaxReasonLength);
        entity.Property(u => u.ManifestJson).HasMaxLength(Payouts.Signed.NostrEvent.MaxJsonLength);
        entity.Ignore(u => u.IsFinal);

        // One live upload per title, OS and version; rejected ones don't block a retry.
        entity.HasIndex(u => new { u.TitleId, u.Os, u.Version }).IsUnique().HasFilter("state <> 'Rejected'").HasDatabaseName("ux_build_uploads_live");
        entity.HasIndex(u => u.BlobName).IsUnique();
        entity.HasIndex(u => new { u.State, u.UpdatedAt });
        entity.HasIndex(u => new { u.DeveloperId, u.UpdatedAt });
        entity.HasOne<Developer>().WithMany().HasForeignKey(u => u.DeveloperId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Title>().WithMany().HasForeignKey(u => u.TitleId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Build>().WithMany().HasForeignKey(u => u.BuildId).OnDelete(DeleteBehavior.Restrict);
    }
}
