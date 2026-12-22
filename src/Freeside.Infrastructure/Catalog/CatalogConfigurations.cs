using Freeside.Core.Catalog;
using Freeside.Infrastructure.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Catalog;

// Every foreign key in the catalog is ON DELETE RESTRICT, and the app role has no DELETE on these
// tables: delisting, pausing or closing never removes a build (project.md P3). Builds also reject
// UPDATE (AddCatalog migration).

internal sealed class DeveloperConfiguration : IEntityTypeConfiguration<Developer>
{
    public void Configure(EntityTypeBuilder<Developer> entity)
    {
        entity.ToTable("developers", t =>
        {
            t.HasCheckConstraint("ck_developers_status", "status IN ('Active', 'Paused', 'Closed')");
            t.HasCheckConstraint("ck_developers_slug", CatalogSql.SlugCheck("slug"));
            t.HasCheckConstraint("ck_developers_refund_window_days", $"refund_window_days BETWEEN {RefundPolicy.FloorDays} AND {Developer.MaxRefundWindowDays}");
        });
        entity.HasKey(d => d.Id);
        entity.Property(d => d.Id).ValueGeneratedNever();
        entity.Property(d => d.Slug).HasMaxLength(Slugs.MaxLength);
        entity.Property(d => d.DisplayName).HasMaxLength(Developer.MaxDisplayNameLength);
        entity.Property(d => d.RefundWindowDays).HasDefaultValue(RefundPolicy.FloorDays);
        entity.Property(d => d.Status).HasConversion<string>().HasMaxLength(16);
        entity.Ignore(d => d.CanSell);
        entity.HasIndex(d => d.Slug).IsUnique().HasDatabaseName("ux_developers_slug");
        entity.Property<NpgsqlTypes.NpgsqlTsVector>(CatalogSearch.VectorProperty).HasColumnName("search_vector")
            .HasComputedColumnSql("setweight(to_tsvector('english', display_name), 'B')", stored: true);
        entity.HasIndex(CatalogSearch.VectorProperty).HasMethod("gin").HasDatabaseName("ix_developers_search_vector");
        entity.HasIndex(d => d.AccountId).HasDatabaseName("ix_developers_account_id");
        entity.HasOne<FreesideUser>().WithMany().HasForeignKey(d => d.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class StorefrontConfiguration : IEntityTypeConfiguration<Storefront>
{
    public void Configure(EntityTypeBuilder<Storefront> entity)
    {
        entity.ToTable("storefronts", t => t.HasCheckConstraint("ck_storefronts_accent_color", "accent_color ~ '^#[0-9a-f]{6}$'"));
        entity.HasKey(s => s.DeveloperId);
        entity.Property(s => s.DeveloperId).ValueGeneratedNever();
        entity.Property(s => s.Tagline).HasMaxLength(Storefront.MaxTaglineLength);
        entity.Property(s => s.About).HasMaxLength(Storefront.MaxAboutLength);
        entity.Property(s => s.AccentColor).HasMaxLength(7);
        entity.HasOne<Developer>().WithOne().HasForeignKey<Storefront>(s => s.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class TitleConfiguration : IEntityTypeConfiguration<Title>
{
    public void Configure(EntityTypeBuilder<Title> entity)
    {
        entity.ToTable("titles", t =>
        {
            t.HasCheckConstraint("ck_titles_status", "status IN ('Draft', 'Held', 'Listed', 'Delisted')");
            t.HasCheckConstraint("ck_titles_classification", "classification IN ('General', 'Mature', 'Adult')");
            t.HasCheckConstraint("ck_titles_slug", CatalogSql.SlugCheck("slug"));

            // The same price rules as TitlePrice, so a bad row can't be written by hand either.
            t.HasCheckConstraint("ck_titles_price", """
                (price_kind IS NULL AND price_unit IS NULL AND price_amount IS NULL AND price_suggested IS NULL)
                OR (price_kind = 'Free' AND price_unit IS NULL AND price_amount IS NULL AND price_suggested IS NULL)
                OR (price_kind = 'Fixed' AND price_unit IS NOT NULL AND price_amount IS NOT NULL AND price_suggested IS NULL)
                OR (price_kind = 'PayWhatYouWant' AND price_unit IS NOT NULL AND price_amount IS NOT NULL AND price_suggested >= price_amount)
                """);
            t.HasCheckConstraint("ck_titles_price_minimum", "price_amount > 0 AND (price_unit <> 'UsdCents' OR price_amount >= 100)");
            t.HasCheckConstraint("ck_titles_listed_has_price", "status IN ('Draft', 'Delisted') OR price_kind IS NOT NULL");
        });
        entity.HasKey(t => t.Id);
        entity.Property(t => t.Id).ValueGeneratedNever();
        entity.Property(t => t.Slug).HasMaxLength(Slugs.MaxLength);
        entity.Property(t => t.Name).HasMaxLength(Title.MaxNameLength);
        entity.Property(t => t.Summary).HasMaxLength(Title.MaxSummaryLength);
        entity.Property(t => t.Description).HasMaxLength(Title.MaxDescriptionLength);
        entity.Property(t => t.SystemRequirements).HasMaxLength(Title.MaxSystemRequirementsLength);
        entity.Property(t => t.Classification).HasConversion<string>().HasMaxLength(16);
        entity.Property(t => t.Status).HasConversion<string>().HasMaxLength(16);
        entity.Ignore(t => t.ContentDescriptors);
        entity.Property<string[]>("_contentDescriptors").HasColumnName("content_descriptors");
        entity.Ignore(t => t.Tags);
        entity.Property<string[]>("_tags").HasColumnName("tags").HasDefaultValueSql("'{}'::text[]");
        entity.Ignore(t => t.Price);
        entity.Ignore(t => t.IsOnSale);
        entity.Property<PriceKind?>("_priceKind").HasColumnName("price_kind").HasConversion<string>().HasMaxLength(16);
        entity.Property<PriceUnit?>("_priceUnit").HasColumnName("price_unit").HasConversion<string>().HasMaxLength(16);
        entity.Property<long?>("_priceAmount").HasColumnName("price_amount");
        entity.Property<long?>("_priceSuggested").HasColumnName("price_suggested");

        entity.HasIndex(t => new { t.DeveloperId, t.Slug }).IsUnique().HasDatabaseName("ux_titles_developer_id_slug");
        entity.HasIndex(t => t.FirstListedAt).HasFilter("status = 'Listed'").HasDatabaseName("ix_titles_listed_first_listed_at");
        entity.HasIndex(t => t.LatestBuildAt).HasFilter("status = 'Listed'").HasDatabaseName("ix_titles_listed_latest_build_at");
        entity.HasIndex("_tags").HasMethod("gin").HasDatabaseName("ix_titles_tags");

        // Full-text search (#72): weighted name > tags and summary > description, kept by Postgres.
        entity.Property<NpgsqlTypes.NpgsqlTsVector>(CatalogSearch.VectorProperty).HasColumnName("search_vector")
            .HasComputedColumnSql(
                "setweight(to_tsvector('english', name), 'A') || setweight(to_tsvector('english', catalog_tags_text(tags)), 'B') || " +
                "setweight(to_tsvector('english', coalesce(summary, '')), 'B') || setweight(to_tsvector('english', coalesce(description, '')), 'C')",
                stored: true);
        entity.HasIndex(CatalogSearch.VectorProperty).HasMethod("gin").HasDatabaseName("ix_titles_search_vector");
        entity.HasOne<Developer>().WithMany().HasForeignKey(t => t.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class BuildConfiguration : IEntityTypeConfiguration<Build>
{
    public void Configure(EntityTypeBuilder<Build> entity)
    {
        entity.ToTable("builds", t =>
        {
            t.HasCheckConstraint("ck_builds_os", "os IN ('Windows', 'MacOS', 'Linux')");
            t.HasCheckConstraint("ck_builds_artifact_sha256", "artifact_sha256 ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("ck_builds_size_bytes", "size_bytes > 0");
        });
        entity.HasKey(b => b.Id);
        entity.Property(b => b.Id).ValueGeneratedNever();
        entity.Property(b => b.TitleId);
        entity.Property(b => b.Os).HasConversion<string>().HasMaxLength(16);
        entity.Property(b => b.Version).HasMaxLength(Build.MaxVersionLength);
        entity.Property(b => b.ArtifactSha256).HasMaxLength(64).IsFixedLength();
        entity.Property(b => b.SizeBytes);
        entity.Property(b => b.FileName).HasMaxLength(Build.MaxFileNameLength);
        entity.Property(b => b.CreatedAt);
        entity.Property(b => b.ManifestJson).HasMaxLength(Payouts.Signed.NostrEvent.MaxJsonLength);
        entity.Ignore(b => b.Sums);
        entity.HasIndex(b => new { b.TitleId, b.Os, b.Version }).IsUnique().HasDatabaseName("ux_builds_title_id_os_version");
        entity.HasOne<Title>().WithMany().HasForeignKey(b => b.TitleId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class TitleVersionConfiguration : IEntityTypeConfiguration<TitleVersion>
{
    public void Configure(EntityTypeBuilder<TitleVersion> entity)
    {
        entity.ToTable("title_versions");
        entity.HasKey(v => new { v.TitleId, v.Version });
        entity.Property(v => v.Version).HasMaxLength(Build.MaxVersionLength);
        entity.Property(v => v.Changelog).HasMaxLength(TitleVersion.MaxChangelogLength);
        entity.Property(v => v.UpdatedAt);
        entity.HasOne<Title>().WithMany().HasForeignKey(v => v.TitleId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal static class CatalogSql
{
    /// <summary>The <see cref="Slugs.IsValid"/> rule in SQL.</summary>
    public static string SlugCheck(string column) =>
        $"{column} ~ '^[a-z0-9]+(-[a-z0-9]+)*$' AND char_length({column}) BETWEEN {Slugs.MinLength} AND {Slugs.MaxLength}";
}
