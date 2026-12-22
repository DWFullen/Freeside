using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Accounts;

/// <summary>
/// One emailed login link. Only the SHA-256 of the token is stored. The address is kept so the
/// link can create the account, and for the per-address limit; rows are purged a day after they
/// expire (AGENTS.md §2, invariant 10).
/// </summary>
internal sealed class LoginLinkRecord
{
    public const int MaxEmailLength = 254;

    public long Id { get; set; }

    public required byte[] TokenHash { get; set; }

    public required string Email { get; set; }

    /// <summary>Upper-cased by Identity's normalizer, as <c>users.normalized_email</c> is.</summary>
    public required string NormalizedEmail { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }

    /// <summary>
    /// Set when a signed-in account asked to add this address (#82): the link then attaches the
    /// address to that account, and only that account, signed in, can use it.
    /// </summary>
    public Guid? AccountId { get; set; }
}

internal sealed class LoginLinkRecordConfiguration : IEntityTypeConfiguration<LoginLinkRecord>
{
    public void Configure(EntityTypeBuilder<LoginLinkRecord> entity)
    {
        entity.ToTable("login_links", t => t.HasCheckConstraint("ck_login_links_token_hash", "octet_length(token_hash) = 32"));
        entity.HasKey(l => l.Id);
        entity.Property(l => l.Id).UseIdentityAlwaysColumn();
        entity.Property(l => l.Email).HasMaxLength(LoginLinkRecord.MaxEmailLength);
        entity.Property(l => l.NormalizedEmail).HasMaxLength(LoginLinkRecord.MaxEmailLength);
        entity.HasIndex(l => l.TokenHash).IsUnique().HasDatabaseName("ux_login_links_token_hash");
        entity.HasIndex(l => new { l.NormalizedEmail, l.CreatedAt }).HasDatabaseName("ix_login_links_normalized_email_created_at");
        entity.HasIndex(l => l.ExpiresAt).HasDatabaseName("ix_login_links_expires_at");
    }
}
