using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiptSignatures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "jws",
                table: "receipts",
                type: "character varying(100000)",
                maxLength: 100000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "key_id",
                table: "receipts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "signed_at",
                table: "receipts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "receipt_keys",
                columns: table => new
                {
                    key_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    x = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    y = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    first_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_receipt_keys", x => x.key_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_receipts_unsigned",
                table: "receipts",
                column: "issued_at",
                filter: "jws IS NULL");

            // Receipt keys are insert-only. On receipts the app may set the signature columns, and
            // only once: the payload and an existing signature never change (ADR 0015).
            migrationBuilder.Sql("""
                ALTER TABLE receipt_keys OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE receipt_keys FROM PUBLIC;
                GRANT SELECT, INSERT ON TABLE receipt_keys TO freeside_app;
                GRANT UPDATE (jws, key_id, signed_at) ON TABLE receipts TO freeside_app;

                DROP TRIGGER receipts_no_update_or_delete ON receipts;
                CREATE TRIGGER receipts_no_delete
                    BEFORE DELETE ON receipts
                    FOR EACH ROW EXECUTE FUNCTION orders_reject_change();

                CREATE FUNCTION receipts_sign_once() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF OLD.jws IS NOT NULL THEN
                        RAISE EXCEPTION 'receipt % is already signed', OLD.id USING ERRCODE = 'restrict_violation';
                    END IF;
                    IF NEW.jws IS NULL OR NEW.key_id IS NULL OR NEW.signed_at IS NULL
                        OR NEW.id <> OLD.id OR NEW.order_id <> OLD.order_id OR NEW.payload <> OLD.payload OR NEW.issued_at <> OLD.issued_at THEN
                        RAISE EXCEPTION 'receipts change only by adding a signature' USING ERRCODE = 'restrict_violation';
                    END IF;
                    RETURN NEW;
                END
                $$;
                ALTER FUNCTION receipts_sign_once() OWNER TO freeside_migrator;
                CREATE TRIGGER receipts_sign_once
                    BEFORE UPDATE ON receipts
                    FOR EACH ROW EXECUTE FUNCTION receipts_sign_once();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS receipts_sign_once ON receipts;
                DROP FUNCTION IF EXISTS receipts_sign_once();
                DROP TRIGGER IF EXISTS receipts_no_delete ON receipts;
                CREATE TRIGGER receipts_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON receipts
                    FOR EACH ROW EXECUTE FUNCTION orders_reject_change();
                REVOKE UPDATE (jws, key_id, signed_at) ON TABLE receipts FROM freeside_app;
                """);

            migrationBuilder.DropTable(
                name: "receipt_keys");

            migrationBuilder.DropIndex(
                name: "ix_receipts_unsigned",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "jws",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "key_id",
                table: "receipts");

            migrationBuilder.DropColumn(
                name: "signed_at",
                table: "receipts");
        }
    }
}
