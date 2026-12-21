using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "downloads",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    entitlement_id = table.Column<Guid>(type: "uuid", nullable: false),
                    build_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_downloads", x => x.id);
                    table.ForeignKey(
                        name: "fk_downloads_builds_build_id",
                        column: x => x.build_id,
                        principalTable: "builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_downloads_entitlements_entitlement_id",
                        column: x => x.entitlement_id,
                        principalTable: "entitlements",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_downloads_build_id",
                table: "downloads",
                column: "build_id");

            migrationBuilder.CreateIndex(
                name: "ix_downloads_entitlement_id_created_at",
                table: "downloads",
                columns: new[] { "entitlement_id", "created_at" });
        
            // One row per download URL handed out (#101): insert-only for everyone.
            migrationBuilder.Sql("""
                ALTER TABLE downloads OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE downloads FROM PUBLIC;
                GRANT SELECT, INSERT ON TABLE downloads TO freeside_app;

                CREATE FUNCTION downloads_reject_change() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'downloads is insert-only: % is not allowed', TG_OP
                        USING ERRCODE = 'restrict_violation';
                END
                $$;
                ALTER FUNCTION downloads_reject_change() OWNER TO freeside_migrator;

                CREATE TRIGGER downloads_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON downloads
                    FOR EACH ROW EXECUTE FUNCTION downloads_reject_change();
                CREATE TRIGGER downloads_no_truncate
                    BEFORE TRUNCATE ON downloads
                    FOR EACH STATEMENT EXECUTE FUNCTION downloads_reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "downloads");

            migrationBuilder.Sql("DROP FUNCTION downloads_reject_change();");
        }
    }
}
