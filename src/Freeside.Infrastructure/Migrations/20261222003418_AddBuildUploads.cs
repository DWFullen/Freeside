using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBuildUploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "build_uploads",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    os = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    declared_size = table.Column<long>(type: "bigint", nullable: false),
                    blob_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    file_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    reject_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    build_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_build_uploads", x => x.id);
                    table.CheckConstraint("ck_build_uploads_promoted", "(state = 'Promoted') = (build_id IS NOT NULL)");
                    table.CheckConstraint("ck_build_uploads_rejected", "(state = 'Rejected') = (reject_reason IS NOT NULL)");
                    table.CheckConstraint("ck_build_uploads_sha256", "sha256 IS NULL OR sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_build_uploads_size", "declared_size > 0");
                    table.CheckConstraint("ck_build_uploads_state", "state IN ('Pending', 'Uploaded', 'Scanning', 'Verified', 'Promoted', 'Rejected')");
                    table.ForeignKey(
                        name: "fk_build_uploads_builds_build_id",
                        column: x => x.build_id,
                        principalTable: "builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_build_uploads_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_build_uploads_titles_title_id",
                        column: x => x.title_id,
                        principalTable: "titles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_build_uploads_blob_name",
                table: "build_uploads",
                column: "blob_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_build_uploads_build_id",
                table: "build_uploads",
                column: "build_id");

            migrationBuilder.CreateIndex(
                name: "ix_build_uploads_developer_id_updated_at",
                table: "build_uploads",
                columns: new[] { "developer_id", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "ix_build_uploads_state_updated_at",
                table: "build_uploads",
                columns: new[] { "state", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "ux_build_uploads_live",
                table: "build_uploads",
                columns: new[] { "title_id", "os", "version" },
                unique: true,
                filter: "state <> 'Rejected'");

            // Uploads change state but are never removed: no DELETE for the app.
            migrationBuilder.Sql("""
                ALTER TABLE build_uploads OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE build_uploads FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE build_uploads TO freeside_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "build_uploads");
        }
    }
}
