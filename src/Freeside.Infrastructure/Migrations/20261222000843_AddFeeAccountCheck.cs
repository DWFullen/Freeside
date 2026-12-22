using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddFeeAccountCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "ck_ledger_entries_fee_account",
                table: "ledger_entries",
                sql: "subject_type <> 'fee-account' OR (entry_type IN ('fee.accrued', 'fee.reserved', 'fee.reservation-released', 'fee.credited-back', 'fee.listing-credited', 'fee.pool-topped-up', 'fee.debit-initiated', 'fee.debit-settled', 'fee.debit-returned', 'fee.pool-refunded') AND fiat_currency = 'USD' AND idempotency_key IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_ledger_entries_fee_account",
                table: "ledger_entries");
        }
    }
}
