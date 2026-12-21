using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRailInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "rail_invoices",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    rail = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    account = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    external_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    order_ref = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    amount_msat = table.Column<long>(type: "bigint", nullable: false),
                    over_paid = table.Column<bool>(type: "boolean", nullable: false),
                    needs_review = table.Column<bool>(type: "boolean", nullable: false),
                    review_reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_rail_invoices", x => x.id);
                    table.CheckConstraint("ck_rail_invoices_amount_msat", "amount_msat > 0");
                    table.CheckConstraint("ck_rail_invoices_review", "needs_review OR review_reason IS NULL");
                    table.CheckConstraint("ck_rail_invoices_state", "state IN ('AwaitingPayment', 'PaymentSeen', 'Confirming', 'Paid', 'PaidLate', 'ExpiredUnderpaid', 'Expired', 'Invalid', 'Cancelled')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_rail_invoices_order_ref",
                table: "rail_invoices",
                column: "order_ref");

            migrationBuilder.CreateIndex(
                name: "ix_rail_invoices_review",
                table: "rail_invoices",
                column: "state",
                filter: "needs_review");

            migrationBuilder.CreateIndex(
                name: "ux_rail_invoices_rail_external_id",
                table: "rail_invoices",
                columns: new[] { "rail", "external_id" },
                unique: true);

            // The app role records state changes (UPDATE) but can't delete invoices.
            migrationBuilder.Sql("""
                ALTER TABLE rail_invoices OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE rail_invoices FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE rail_invoices TO freeside_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "rail_invoices");
        }
    }
}
