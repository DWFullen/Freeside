using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSignedPayoutConfigs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "payout_bindings",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    nip05 = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    pub_key = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    approved_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payout_bindings", x => x.id);
                    table.CheckConstraint("ck_payout_bindings_pubkey", "pub_key ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "fk_payout_bindings_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "payout_configs",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    event_id = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    event_json = table.Column<string>(type: "character varying(16384)", maxLength: 16384, nullable: false),
                    payload_protected = table.Column<string>(type: "text", nullable: false),
                    payload_sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    not_before = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payout_configs", x => x.id);
                    table.CheckConstraint("ck_payout_configs_hex", "event_id ~ '^[0-9a-f]{64}$' AND payload_sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_payout_configs_seq", "seq >= 1");
                    table.ForeignKey(
                        name: "fk_payout_configs_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_payout_bindings_developer_id_id",
                table: "payout_bindings",
                columns: new[] { "developer_id", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_payout_configs_developer_id_seq",
                table: "payout_configs",
                columns: new[] { "developer_id", "seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_payout_configs_event_id",
                table: "payout_configs",
                column: "event_id",
                unique: true);

            // payments.md §3.5, §5.1: bindings and configs are insert-only for everyone, so a
            // database writer can't roll a developer back or edit a binding in place.
            migrationBuilder.Sql("""
                CREATE FUNCTION payout_signing_reject_change() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% is insert-only: % is not allowed', TG_TABLE_NAME, TG_OP
                        USING ERRCODE = 'restrict_violation';
                END
                $$;
                ALTER FUNCTION payout_signing_reject_change() OWNER TO freeside_migrator;

                ALTER TABLE payout_bindings OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE payout_bindings FROM PUBLIC;
                GRANT SELECT, INSERT ON TABLE payout_bindings TO freeside_app;
                CREATE TRIGGER payout_bindings_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON payout_bindings
                    FOR EACH ROW EXECUTE FUNCTION payout_signing_reject_change();
                CREATE TRIGGER payout_bindings_no_truncate
                    BEFORE TRUNCATE ON payout_bindings
                    FOR EACH STATEMENT EXECUTE FUNCTION payout_signing_reject_change();

                ALTER TABLE payout_configs OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE payout_configs FROM PUBLIC;
                GRANT SELECT, INSERT ON TABLE payout_configs TO freeside_app;
                CREATE TRIGGER payout_configs_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON payout_configs
                    FOR EACH ROW EXECUTE FUNCTION payout_signing_reject_change();
                CREATE TRIGGER payout_configs_no_truncate
                    BEFORE TRUNCATE ON payout_configs
                    FOR EACH STATEMENT EXECUTE FUNCTION payout_signing_reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "payout_bindings");

            migrationBuilder.DropTable(
                name: "payout_configs");

            migrationBuilder.Sql("DROP FUNCTION payout_signing_reject_change();");
        }
    }
}
