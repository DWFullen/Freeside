using Freeside.Core.Onboarding;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Onboarding;

internal sealed class DeveloperApplicationConfiguration : IEntityTypeConfiguration<DeveloperApplication>
{
    public void Configure(EntityTypeBuilder<DeveloperApplication> entity)
    {
        entity.ToTable("developer_applications", t =>
        {
            t.HasCheckConstraint("ck_developer_applications_status", $"status IN ({OrderSql.Names<ApplicationStatus>()})");
            t.HasCheckConstraint("ck_developer_applications_approved", "status <> 'Approved' OR developer_id IS NOT NULL");
            t.HasCheckConstraint("ck_developer_applications_submitted", "status = 'Open' OR (submitted_at IS NOT NULL AND site_verified_at IS NOT NULL AND agreement_accepted_at IS NOT NULL)");
        });
        entity.HasKey(a => a.Id);
        entity.Property(a => a.Id).ValueGeneratedNever();
        entity.Property(a => a.Slug).HasMaxLength(Core.Catalog.Slugs.MaxLength);
        entity.Property(a => a.DisplayName).HasMaxLength(Core.Catalog.Developer.MaxDisplayNameLength);
        entity.Property(a => a.Site).HasMaxLength(DeveloperApplication.MaxSiteLength);
        entity.Property(a => a.SiteToken).HasMaxLength(32).IsFixedLength();
        entity.Property(a => a.AgreementVersion).HasMaxLength(64);
        entity.Property(a => a.Status).HasConversion<string>().HasMaxLength(16);
        entity.Property<string[]>("_reviewReasons").HasColumnName("review_reasons");
        entity.Ignore(a => a.ReviewReasons);
        entity.Ignore(a => a.IsLive);
        entity.Property(a => a.DecidedBy).HasMaxLength(64);
        entity.Property(a => a.DecisionNote).HasMaxLength(DeveloperApplication.MaxDecisionNoteLength);

        // One live application per account.
        entity.HasIndex(a => a.AccountId).IsUnique().HasFilter("status IN ('Open', 'InReview')").HasDatabaseName("ux_developer_applications_account_live");
        entity.HasIndex(a => a.SubmittedAt).HasFilter("status = 'InReview'").HasDatabaseName("ix_developer_applications_review");
        entity.HasOne<FreesideUser>().WithMany().HasForeignKey(a => a.AccountId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<Core.Catalog.Developer>().WithMany().HasForeignKey(a => a.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}
