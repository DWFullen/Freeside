using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddFeeDebits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "fee_mandates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_ref = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    debit_class = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    authorized_by = table.Column<Guid>(type: "uuid", nullable: false),
                    authorization_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    authorization_sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    authorized_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    end_reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fee_mandates", x => x.id);
                    table.CheckConstraint("ck_fee_mandates_class", "debit_class IN ('Ccd', 'Ppd', 'Web')");
                    table.CheckConstraint("ck_fee_mandates_no_bank_numbers", "provider_ref !~ '[0-9]{9,}'");
                    table.CheckConstraint("ck_fee_mandates_sha", "authorization_sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_fee_mandates_status", "status IN ('Active', 'Invalid', 'Revoked')");
                    table.ForeignKey(
                        name: "fk_fee_mandates_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "fee_debits",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    mandate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    amount_minor = table.Column<long>(type: "bigint", nullable: false),
                    attempt = table.Column<int>(type: "integer", nullable: false),
                    first_debit_id = table.Column<Guid>(type: "uuid", nullable: true),
                    debit_on = table.Column<DateOnly>(type: "date", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    provider_debit_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    initiated_minor = table.Column<long>(type: "bigint", nullable: true),
                    return_code = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    announced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    initiated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fee_debits", x => x.id);
                    table.CheckConstraint("ck_fee_debits_amounts", "amount_minor > 0 AND (initiated_minor IS NULL OR (initiated_minor > 0 AND initiated_minor <= amount_minor))");
                    table.CheckConstraint("ck_fee_debits_attempt", "attempt BETWEEN 1 AND 3 AND ((attempt = 1) = (first_debit_id IS NULL))");
                    table.CheckConstraint("ck_fee_debits_state", "state IN ('Announced', 'Initiated', 'Settled', 'Returned', 'Cancelled')");
                    table.ForeignKey(
                        name: "fk_fee_debits_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_fee_debits_fee_mandates_mandate_id",
                        column: x => x.mandate_id,
                        principalTable: "fee_mandates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_fee_debits_developer_id_announced_at",
                table: "fee_debits",
                columns: new[] { "developer_id", "announced_at" });

            migrationBuilder.CreateIndex(
                name: "ix_fee_debits_mandate_id",
                table: "fee_debits",
                column: "mandate_id");

            migrationBuilder.CreateIndex(
                name: "ux_fee_debits_open",
                table: "fee_debits",
                column: "developer_id",
                unique: true,
                filter: "state IN ('Announced', 'Initiated')");

            migrationBuilder.CreateIndex(
                name: "ux_fee_mandates_active",
                table: "fee_mandates",
                column: "developer_id",
                unique: true,
                filter: "status = 'Active'");

            // Mandates and debits change state but are never removed: no DELETE for the app.
            migrationBuilder.Sql("""
                ALTER TABLE fee_mandates OWNER TO freeside_migrator;
                ALTER TABLE fee_debits OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE fee_mandates, fee_debits FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE fee_mandates, fee_debits TO freeside_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "fee_debits");

            migrationBuilder.DropTable(
                name: "fee_mandates");
        }
    }
}
