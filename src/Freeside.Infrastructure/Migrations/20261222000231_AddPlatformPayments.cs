using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "platform_payments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    purpose = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    subject_id = table.Column<Guid>(type: "uuid", nullable: false),
                    usd_minor = table.Column<long>(type: "bigint", nullable: false),
                    amount_msat = table.Column<long>(type: "bigint", nullable: false),
                    rate = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    rate_source = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    rate_as_of = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    paid_by_invoice = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    review_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_platform_payments", x => x.id);
                    table.CheckConstraint("ck_platform_payments_amounts", "usd_minor >= 100 AND amount_msat > 0 AND amount_msat % 1000 = 0");
                    table.CheckConstraint("ck_platform_payments_paid", "state <> 'Paid' OR paid_by_invoice IS NOT NULL");
                    table.CheckConstraint("ck_platform_payments_purpose", "purpose IN ('ListingFee', 'PoolTopUp')");
                    table.CheckConstraint("ck_platform_payments_state", "state IN ('AwaitingPayment', 'Paid', 'Closed', 'Review')");
                    table.ForeignKey(
                        name: "fk_platform_payments_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_platform_payments_developer_id_created_at",
                table: "platform_payments",
                columns: new[] { "developer_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ux_platform_payments_paid_subject",
                table: "platform_payments",
                columns: new[] { "purpose", "subject_id" },
                unique: true,
                filter: "state = 'Paid'");

            // Payments to the platform change state but are never removed: no DELETE for the app.
            migrationBuilder.Sql("""
                ALTER TABLE platform_payments OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE platform_payments FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE platform_payments TO freeside_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "platform_payments");
        }
    }
}
