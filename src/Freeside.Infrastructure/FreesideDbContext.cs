using Freeside.Core.Catalog;
using Freeside.Core.Ledger;
using Freeside.Core.Orders;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payments.Lnurl;
using Freeside.Infrastructure.Payouts;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure;

/// <summary>
/// The app database. Accounts use Identity's user tables (no roles) at schema version 3, which
/// adds passkeys; the version comes from <c>IdentityOptions.Stores</c>, which
/// <c>AddFreesideDatabase</c> and <see cref="FreesideDbContextOptions"/> both set.
/// </summary>
public sealed class FreesideDbContext(DbContextOptions<FreesideDbContext> options)
    : IdentityUserContext<FreesideUser, Guid>(options), IDataProtectionKeyContext
{
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();

    /// <summary>Data Protection's key ring, shared by Web and Worker (encrypted with a Key Vault key outside regtest).</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public DbSet<Developer> Developers => Set<Developer>();

    public DbSet<Storefront> Storefronts => Set<Storefront>();

    public DbSet<Title> Titles => Set<Title>();

    public DbSet<Build> Builds => Set<Build>();

    public DbSet<TitleVersion> TitleVersions => Set<TitleVersion>();

    public DbSet<Core.Uploads.BuildUpload> BuildUploads => Set<Core.Uploads.BuildUpload>();

    public DbSet<Core.Media.TitleMedia> TitleMedia => Set<Core.Media.TitleMedia>();

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<Fees.PlatformPayment> PlatformPayments => Set<Fees.PlatformPayment>();

    public DbSet<Fees.FeeMandate> FeeMandates => Set<Fees.FeeMandate>();

    public DbSet<Fees.FeeDebit> FeeDebits => Set<Fees.FeeDebit>();

    public DbSet<Fees.PoolAlertState> PoolAlertStates => Set<Fees.PoolAlertState>();

    public DbSet<OrderLine> OrderLines => Set<OrderLine>();

    public DbSet<Entitlement> Entitlements => Set<Entitlement>();

    public DbSet<Core.Refunds.RefundRequest> RefundRequests => Set<Core.Refunds.RefundRequest>();

    public DbSet<Receipt> Receipts => Set<Receipt>();

    internal DbSet<JobRecord> Jobs => Set<JobRecord>();

    internal DbSet<InboxRecord> Inbox => Set<InboxRecord>();

    internal DbSet<OutboxRecord> Outbox => Set<OutboxRecord>();

    internal DbSet<RailInvoiceRecord> RailInvoices => Set<RailInvoiceRecord>();

    internal DbSet<Payments.RailBreakerRecord> RailBreakers => Set<Payments.RailBreakerRecord>();

    internal DbSet<Payments.RailRejectionRecord> RailRejections => Set<Payments.RailRejectionRecord>();

    internal DbSet<LoginLinkRecord> LoginLinks => Set<LoginLinkRecord>();

    internal DbSet<OnchainPayoutStore> OnchainPayoutStores => Set<OnchainPayoutStore>();

    internal DbSet<LnurlInvoiceRecord> LnurlInvoices => Set<LnurlInvoiceRecord>();

    internal DbSet<Artifacts.DownloadRecord> Downloads => Set<Artifacts.DownloadRecord>();

    internal DbSet<Payouts.Signed.PayoutBindingRecord> PayoutBindings => Set<Payouts.Signed.PayoutBindingRecord>();

    internal DbSet<Payouts.Signed.PayoutConfigRecord> PayoutConfigs => Set<Payouts.Signed.PayoutConfigRecord>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<FreesideUser>(user =>
        {
            user.ToTable("users");

            // Unique in the database, not only in Identity's validator, so two concurrent sign-ups
            // for one address can't make two accounts.
            user.HasIndex(u => u.NormalizedEmail).IsUnique().HasFilter("normalized_email IS NOT NULL").HasDatabaseName("ux_users_normalized_email");
            user.HasIndex(u => u.NormalizedUserName).HasDatabaseName("ux_users_normalized_user_name");
        });
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        builder.Entity<IdentityUserPasskey<Guid>>().ToTable("user_passkeys");
        builder.Entity<DataProtectionKey>().ToTable("data_protection_keys");

        builder.ApplyConfigurationsFromAssembly(typeof(FreesideDbContext).Assembly);
    }
}
