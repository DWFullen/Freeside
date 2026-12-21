using Freeside.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeside.Infrastructure.Payouts;

internal sealed class OnchainPayoutStoreConfiguration : IEntityTypeConfiguration<OnchainPayoutStore>
{
    public const string TableName = "onchain_payout_stores";

    public void Configure(EntityTypeBuilder<OnchainPayoutStore> entity)
    {
        entity.ToTable(TableName, t =>
        {
            t.HasCheckConstraint("ck_onchain_payout_stores_network", "network IN ('Regtest', 'Signet', 'Testnet4', 'Mainnet')");
            t.HasCheckConstraint("ck_onchain_payout_stores_script_type", "script_type IN ('P2wpkh', 'P2tr')");
            t.HasCheckConstraint("ck_onchain_payout_stores_sha256", "descriptor_sha256 ~ '^[0-9a-f]{64}$'");
        });
        entity.HasKey(s => s.Id);
        entity.Property(s => s.Id).ValueGeneratedNever();
        entity.Property(s => s.BtcpayStoreId).HasMaxLength(OnchainPayoutStore.MaxStoreIdLength);
        entity.Property(s => s.Network).HasConversion<string>().HasMaxLength(16);
        entity.Property(s => s.ScriptType).HasConversion<string>().HasMaxLength(8);
        entity.Property(s => s.DescriptorProtected).HasMaxLength(4_000);
        entity.Property(s => s.DescriptorSha256).HasMaxLength(64).IsFixedLength();
        entity.Property(s => s.CorrelationId).HasMaxLength(128);

        entity.HasIndex(s => s.BtcpayStoreId).IsUnique().HasDatabaseName("ux_onchain_payout_stores_btcpay_store_id");
        entity.HasIndex(s => new { s.DeveloperId, s.DescriptorSha256 }).IsUnique().HasDatabaseName("ux_onchain_payout_stores_developer_key");
        entity.HasOne<Developer>().WithMany().HasForeignKey(s => s.DeveloperId).OnDelete(DeleteBehavior.Restrict);
    }
}
