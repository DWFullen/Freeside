using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Payouts.Signed;

/// <summary>
/// Which NIP-05 identifier and key sign a developer's payout configs (payments.md §5.1).
/// Insert-only. The active binding is the newest approved row; it's public (the storefront and
/// the transparency endpoint show it), so a change can be seen.
/// </summary>
internal sealed class PayoutBindingRecord
{
    public long Id { get; set; }

    public Guid DeveloperId { get; set; }

    public string Nip05 { get; set; } = "";

    public string PubKey { get; set; } = "";

    /// <summary>Who approved it: <c>onboarding</c> for a developer's first, or an operator. Null: pending.</summary>
    public string? ApprovedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string CorrelationId { get; set; } = "";
}

/// <summary>
/// One accepted payout config (payments.md §3): the public commitment event, and the payload,
/// encrypted. Insert-only, so a database writer can't delete the newest to roll a developer back;
/// the active config is computed, never stored as a pointer (§3.5).
/// </summary>
internal sealed class PayoutConfigRecord
{
    public long Id { get; set; }

    public Guid DeveloperId { get; set; }

    public long Seq { get; set; }

    public string EventId { get; set; } = "";

    /// <summary>The signed commitment event, as published. Public.</summary>
    public string EventJson { get; set; } = "";

    /// <summary>The payload, Data Protection encrypted (AGENTS.md invariant 8). Confidential.</summary>
    public string PayloadProtected { get; set; } = "";

    public string PayloadSha256 { get; set; } = "";

    public DateTimeOffset NotBefore { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string CorrelationId { get; set; } = "";
}

internal sealed class PayoutBindingConfiguration : IEntityTypeConfiguration<PayoutBindingRecord>
{
    public void Configure(EntityTypeBuilder<PayoutBindingRecord> entity)
    {
        entity.ToTable("payout_bindings", t => t.HasCheckConstraint("ck_payout_bindings_pubkey", "pub_key ~ '^[0-9a-f]{64}$'"));
        entity.HasKey(b => b.Id);
        entity.Property(b => b.Id).UseIdentityAlwaysColumn();
        entity.Property(b => b.Nip05).HasMaxLength(254);
        entity.Property(b => b.PubKey).HasMaxLength(64).IsFixedLength();
        entity.Property(b => b.ApprovedBy).HasMaxLength(64);
        entity.Property(b => b.CorrelationId).HasMaxLength(128);
        entity.HasIndex(b => new { b.DeveloperId, b.Id });
        entity.HasOne<Core.Catalog.Developer>().WithMany().HasForeignKey(b => b.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PayoutConfigConfiguration : IEntityTypeConfiguration<PayoutConfigRecord>
{
    public void Configure(EntityTypeBuilder<PayoutConfigRecord> entity)
    {
        entity.ToTable("payout_configs", t =>
        {
            t.HasCheckConstraint("ck_payout_configs_seq", "seq >= 1");
            t.HasCheckConstraint("ck_payout_configs_hex", "event_id ~ '^[0-9a-f]{64}$' AND payload_sha256 ~ '^[0-9a-f]{64}$'");
        });
        entity.HasKey(c => c.Id);
        entity.Property(c => c.Id).UseIdentityAlwaysColumn();
        entity.Property(c => c.EventId).HasMaxLength(64).IsFixedLength();
        entity.Property(c => c.EventJson).HasMaxLength(NostrEvent.MaxJsonLength);
        entity.Property(c => c.PayloadSha256).HasMaxLength(64).IsFixedLength();
        entity.Property(c => c.CorrelationId).HasMaxLength(128);
        entity.HasIndex(c => new { c.DeveloperId, c.Seq }).IsUnique();
        entity.HasIndex(c => c.EventId).IsUnique();
        entity.HasOne<Core.Catalog.Developer>().WithMany().HasForeignKey(c => c.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}
