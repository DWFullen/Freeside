using Microsoft.EntityFrameworkCore;

namespace Freeside.Infrastructure.Tests;

[Collection(nameof(PostgresDatabase))]
public sealed class MigrationTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Migrations_apply_to_an_empty_database_as_a_non_superuser()
    {
        await using var db = PostgresFixture.CreateContext(postgres.MigratorConnectionString);

        Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        var applied = await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);
        Assert.Contains(applied, m => m.EndsWith("_InitialLedger", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddWorkQueues", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddRailInvoices", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddAccounts", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCatalog", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddOrders", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddOnchainPayoutStores", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddLnurlInvoices", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddRailInvoiceDestination", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddDownloads", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddFreeClaims", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddSignedPayoutConfigs", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPlatformPayments", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddFeeAccountCheck", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddFeeDebits", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPoolAlertStates", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddBuildUploads", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddUploadViolations", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddUploadWritableUntil", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddUploadManifests", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddBuildManifests", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddTitleVersions", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddAgeAttestation", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddTitleTagsAndLatestBuild", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCatalogSearch", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddRefundRequests", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddRefundExecution", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddRefundSla", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddDeveloperApplications", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddOrderGeoEvidence", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddClaimCodeStates", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddReceiptSignatures", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddBuildRetention", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddTaxThresholdAlerts", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddReconciliation", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddOperatorReviews", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddDmcaNotices", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddOperatorTakedowns", StringComparison.Ordinal));
        Assert.False(await PostgresFixture.ScalarAsync<bool>(postgres.SuperuserConnectionString,
            $"SELECT rolsuper FROM pg_roles WHERE rolname = '{PostgresFixture.MigratorLogin}'"));
    }

    [Fact]
    public void The_model_has_no_changes_missing_from_the_migrations()
    {
        using var db = new FreesideDesignTimeDbContextFactory().CreateDbContext([]);

        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData("ledger_entries")]
    [InlineData("jobs")]
    [InlineData("inbox_messages")]
    [InlineData("outbox_messages")]
    [InlineData("rail_invoices")]
    [InlineData("users")]
    [InlineData("user_passkeys")]
    [InlineData("data_protection_keys")]
    [InlineData("login_links")]
    [InlineData("developers")]
    [InlineData("storefronts")]
    [InlineData("titles")]
    [InlineData("builds")]
    [InlineData("orders")]
    [InlineData("order_lines")]
    [InlineData("entitlements")]
    [InlineData("receipts")]
    [InlineData("onchain_payout_stores")]
    [InlineData("lnurl_invoices")]
    [InlineData("title_holds")]
    [InlineData("artifact_blocks")]
    public async Task Tables_are_owned_by_the_migrator_role(string table) =>
        Assert.Equal("freeside_migrator", await PostgresFixture.ScalarAsync<string>(postgres.SuperuserConnectionString,
            $"SELECT tableowner FROM pg_tables WHERE tablename = '{table}'"));
}
