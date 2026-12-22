using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRefundRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "refund_window_days",
                table: "developers",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.CreateTable(
                name: "refund_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entitlement_id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    holder_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    holder_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    amount_msat = table.Column<long>(type: "bigint", nullable: false),
                    usd_minor = table.Column<long>(type: "bigint", nullable: false),
                    fee_minor = table.Column<long>(type: "bigint", nullable: false),
                    eligibility = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    destination_kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    destination = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    buyer_note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_refund_requests", x => x.id);
                    table.CheckConstraint("ck_refund_requests_amounts", "amount_msat > 0 AND usd_minor >= 0 AND fee_minor >= 0");
                    table.CheckConstraint("ck_refund_requests_destination_kind", "destination_kind IN ('OnchainAddress', 'LightningAddress', 'LightningInvoice')");
                    table.CheckConstraint("ck_refund_requests_eligibility", "eligibility IN ('Floor', 'DeveloperWindow', 'Discretionary')");
                    table.CheckConstraint("ck_refund_requests_status", "status IN ('Requested', 'Approved', 'Sent', 'Completed', 'Declined')");
                    table.ForeignKey(
                        name: "fk_refund_requests_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_refund_requests_entitlements_entitlement_id",
                        column: x => x.entitlement_id,
                        principalTable: "entitlements",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_refund_requests_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_refund_requests_titles_title_id",
                        column: x => x.title_id,
                        principalTable: "titles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_developers_refund_window_days",
                table: "developers",
                sql: "refund_window_days BETWEEN 30 AND 365");

            migrationBuilder.CreateIndex(
                name: "ix_refund_requests_developer_queue",
                table: "refund_requests",
                columns: new[] { "developer_id", "status", "due_at" });

            migrationBuilder.CreateIndex(
                name: "ix_refund_requests_holder",
                table: "refund_requests",
                columns: new[] { "holder_kind", "holder_id", "requested_at" });

            migrationBuilder.CreateIndex(
                name: "ix_refund_requests_order_id",
                table: "refund_requests",
                column: "order_id");

            migrationBuilder.CreateIndex(
                name: "ix_refund_requests_title_id",
                table: "refund_requests",
                column: "title_id");

            migrationBuilder.CreateIndex(
                name: "ux_refund_requests_entitlement_live",
                table: "refund_requests",
                column: "entitlement_id",
                unique: true,
                filter: "status <> 'Declined'");

            migrationBuilder.Sql("ALTER TABLE refund_requests OWNER TO freeside_migrator; REVOKE ALL ON TABLE refund_requests FROM PUBLIC; GRANT SELECT, INSERT, UPDATE ON TABLE refund_requests TO freeside_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "refund_requests");

            migrationBuilder.DropCheckConstraint(
                name: "ck_developers_refund_window_days",
                table: "developers");

            migrationBuilder.DropColumn(
                name: "refund_window_days",
                table: "developers");
        }
    }
}
