using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOnchainPayoutStores : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "onchain_payout_stores",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    btcpay_store_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    network = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    script_type = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    descriptor_protected = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    descriptor_sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_onchain_payout_stores", x => x.id);
                    table.CheckConstraint("ck_onchain_payout_stores_network", "network IN ('Regtest', 'Signet', 'Testnet4', 'Mainnet')");
                    table.CheckConstraint("ck_onchain_payout_stores_script_type", "script_type IN ('P2wpkh', 'P2tr')");
                    table.CheckConstraint("ck_onchain_payout_stores_sha256", "descriptor_sha256 ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "fk_onchain_payout_stores_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ux_onchain_payout_stores_btcpay_store_id",
                table: "onchain_payout_stores",
                column: "btcpay_store_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_onchain_payout_stores_developer_key",
                table: "onchain_payout_stores",
                columns: new[] { "developer_id", "descriptor_sha256" },
                unique: true);

            // A store's key is set once (#83, project.md P4): rows are insert-only for everyone,
            // and the app role gets no UPDATE or DELETE.
            migrationBuilder.Sql("""
                ALTER TABLE onchain_payout_stores OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE onchain_payout_stores FROM PUBLIC;
                GRANT SELECT, INSERT ON TABLE onchain_payout_stores TO freeside_app;

                CREATE FUNCTION onchain_payout_stores_reject_change() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'onchain_payout_stores is insert-only: % is not allowed', TG_OP
                        USING ERRCODE = 'restrict_violation';
                END
                $$;
                ALTER FUNCTION onchain_payout_stores_reject_change() OWNER TO freeside_migrator;

                CREATE TRIGGER onchain_payout_stores_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON onchain_payout_stores
                    FOR EACH ROW EXECUTE FUNCTION onchain_payout_stores_reject_change();
                CREATE TRIGGER onchain_payout_stores_no_truncate
                    BEFORE TRUNCATE ON onchain_payout_stores
                    FOR EACH STATEMENT EXECUTE FUNCTION onchain_payout_stores_reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "onchain_payout_stores");

            migrationBuilder.Sql("DROP FUNCTION onchain_payout_stores_reject_change();");
        }
    }
}
