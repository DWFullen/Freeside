using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "orders",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    holder_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    holder_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    over_paid = table.Column<bool>(type: "boolean", nullable: false),
                    needs_review = table.Column<bool>(type: "boolean", nullable: false),
                    review_reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    entitlements_granted = table.Column<bool>(type: "boolean", nullable: false),
                    usd_minor = table.Column<long>(type: "bigint", nullable: false),
                    amount_msat = table.Column<long>(type: "bigint", nullable: false),
                    rate = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    rate_source = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    rate_as_of = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    fee_bps = table.Column<int>(type: "integer", nullable: false),
                    fee_minor = table.Column<long>(type: "bigint", nullable: false),
                    fee_reservation = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    buyer_us_state = table.Column<string>(type: "character(2)", fixedLength: true, maxLength: 2, nullable: false),
                    buyer_zip = table.Column<string>(type: "character(5)", fixedLength: true, maxLength: 5, nullable: false),
                    paid_by_invoice = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_orders", x => x.id);
                    table.CheckConstraint("ck_orders_amounts", "usd_minor >= 100 AND amount_msat > 0 AND amount_msat % 1000 = 0");
                    table.CheckConstraint("ck_orders_buyer", "buyer_us_state ~ '^[A-Z]{2}$' AND buyer_zip ~ '^[0-9]{5}$'");
                    table.CheckConstraint("ck_orders_fee", "fee_bps BETWEEN 0 AND 10000 AND fee_minor >= 0 AND fee_minor <= usd_minor");
                    table.CheckConstraint("ck_orders_fee_reservation", "fee_reservation IN ('None', 'Held', 'Consumed', 'Released')");
                    table.CheckConstraint("ck_orders_holder_kind", "holder_kind IN ('Account', 'ClaimToken')");
                    table.CheckConstraint("ck_orders_review", "needs_review OR review_reason IS NULL");
                    table.CheckConstraint("ck_orders_state", "state IN ('AwaitingPayment', 'PaymentSeen', 'Confirming', 'Paid', 'PaidLate', 'ExpiredUnderpaid', 'Expired', 'Invalid', 'Cancelled', 'CheckoutRefused')");
                    table.ForeignKey(
                        name: "fk_orders_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "order_lines",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    usd_minor = table.Column<long>(type: "bigint", nullable: false),
                    amount_msat = table.Column<long>(type: "bigint", nullable: false),
                    version_scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_order_lines", x => x.id);
                    table.CheckConstraint("ck_order_lines_amounts", "usd_minor >= 0 AND amount_msat >= 0");
                    table.ForeignKey(
                        name: "fk_order_lines_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_order_lines_titles_title_id",
                        column: x => x.title_id,
                        principalTable: "titles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "receipts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    payload = table.Column<string>(type: "character varying(64000)", maxLength: 64000, nullable: false),
                    issued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_receipts", x => x.id);
                    table.ForeignKey(
                        name: "fk_receipts_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "entitlements",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_line_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    holder_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    holder_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    version_scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_entitlements", x => x.id);
                    table.CheckConstraint("ck_entitlements_holder_kind", "holder_kind IN ('Account', 'ClaimToken')");
                    table.CheckConstraint("ck_entitlements_status", "status IN ('Active', 'Frozen', 'Revoked')");
                    table.ForeignKey(
                        name: "fk_entitlements_order_lines_order_line_id",
                        column: x => x.order_line_id,
                        principalTable: "order_lines",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_entitlements_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_entitlements_titles_title_id",
                        column: x => x.title_id,
                        principalTable: "titles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_entitlements_holder_title",
                table: "entitlements",
                columns: new[] { "holder_kind", "holder_id", "title_id" });

            migrationBuilder.CreateIndex(
                name: "ix_entitlements_order_id",
                table: "entitlements",
                column: "order_id");

            migrationBuilder.CreateIndex(
                name: "ix_entitlements_title_id",
                table: "entitlements",
                column: "title_id");

            migrationBuilder.CreateIndex(
                name: "ux_entitlements_order_line_id",
                table: "entitlements",
                column: "order_line_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_order_lines_title_id",
                table: "order_lines",
                column: "title_id");

            migrationBuilder.CreateIndex(
                name: "ux_order_lines_order_id_title_id",
                table: "order_lines",
                columns: new[] { "order_id", "title_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_orders_developer_id_created_at",
                table: "orders",
                columns: new[] { "developer_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_orders_holder",
                table: "orders",
                columns: new[] { "holder_kind", "holder_id" });

            migrationBuilder.CreateIndex(
                name: "ix_orders_review",
                table: "orders",
                column: "state",
                filter: "needs_review");

            migrationBuilder.CreateIndex(
                name: "ux_receipts_order_id",
                table: "receipts",
                column: "order_id",
                unique: true);

            // Entitlements are revoked, never removed (project.md P3), and order lines and
            // receipts never change once written. The app role gets no DELETE on any of these;
            // triggers reject UPDATE, DELETE and TRUNCATE on order lines and receipts for everyone.
            // #102 adds the receipt signature column and decides how it is written.
            migrationBuilder.Sql("""
                ALTER TABLE orders OWNER TO freeside_migrator;
                ALTER TABLE order_lines OWNER TO freeside_migrator;
                ALTER TABLE entitlements OWNER TO freeside_migrator;
                ALTER TABLE receipts OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE orders, order_lines, entitlements, receipts FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE orders, entitlements TO freeside_app;
                GRANT SELECT, INSERT ON TABLE order_lines, receipts TO freeside_app;

                CREATE FUNCTION orders_reject_change() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% is insert-only: % is not allowed', TG_TABLE_NAME, TG_OP
                        USING ERRCODE = 'restrict_violation';
                END
                $$;
                ALTER FUNCTION orders_reject_change() OWNER TO freeside_migrator;

                CREATE TRIGGER order_lines_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON order_lines
                    FOR EACH ROW EXECUTE FUNCTION orders_reject_change();
                CREATE TRIGGER order_lines_no_truncate
                    BEFORE TRUNCATE ON order_lines
                    FOR EACH STATEMENT EXECUTE FUNCTION orders_reject_change();
                CREATE TRIGGER receipts_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON receipts
                    FOR EACH ROW EXECUTE FUNCTION orders_reject_change();
                CREATE TRIGGER receipts_no_truncate
                    BEFORE TRUNCATE ON receipts
                    FOR EACH STATEMENT EXECUTE FUNCTION orders_reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "entitlements");

            migrationBuilder.DropTable(
                name: "receipts");

            migrationBuilder.DropTable(
                name: "order_lines");

            migrationBuilder.DropTable(
                name: "orders");

            migrationBuilder.Sql("DROP FUNCTION orders_reject_change();");
        }
    }
}
