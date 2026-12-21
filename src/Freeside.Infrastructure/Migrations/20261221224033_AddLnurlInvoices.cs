using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLnurlInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "lnurl_invoices",
                columns: table => new
                {
                    payment_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    account = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    bolt11 = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    verify_url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    amount_msat = table.Column<long>(type: "bigint", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lnurl_invoices", x => x.payment_hash);
                    table.CheckConstraint("ck_lnurl_invoices_amount_msat", "amount_msat > 0");
                    table.CheckConstraint("ck_lnurl_invoices_payment_hash", "payment_hash ~ '^[0-9a-f]{64}$'");
                });

            // Written once when the invoice is made (#93): insert-only for everyone.
            migrationBuilder.Sql("""
                ALTER TABLE lnurl_invoices OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE lnurl_invoices FROM PUBLIC;
                GRANT SELECT, INSERT ON TABLE lnurl_invoices TO freeside_app;

                CREATE FUNCTION lnurl_invoices_reject_change() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'lnurl_invoices is insert-only: % is not allowed', TG_OP
                        USING ERRCODE = 'restrict_violation';
                END
                $$;
                ALTER FUNCTION lnurl_invoices_reject_change() OWNER TO freeside_migrator;

                CREATE TRIGGER lnurl_invoices_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON lnurl_invoices
                    FOR EACH ROW EXECUTE FUNCTION lnurl_invoices_reject_change();
                CREATE TRIGGER lnurl_invoices_no_truncate
                    BEFORE TRUNCATE ON lnurl_invoices
                    FOR EACH STATEMENT EXECUTE FUNCTION lnurl_invoices_reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "lnurl_invoices");

            migrationBuilder.Sql("DROP FUNCTION lnurl_invoices_reject_change();");
        }
    }
}
