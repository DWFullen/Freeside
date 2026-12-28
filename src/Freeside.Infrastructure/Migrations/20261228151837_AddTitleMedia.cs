using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTitleMedia : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "title_media",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    alt_text = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    blob_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    source_kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    source_width = table.Column<int>(type: "integer", nullable: false),
                    source_height = table.Column<int>(type: "integer", nullable: false),
                    source_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    source_bytes = table.Column<long>(type: "bigint", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    width = table.Column<int>(type: "integer", nullable: true),
                    height = table.Column<int>(type: "integer", nullable: true),
                    thumb_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    thumb_width = table.Column<int>(type: "integer", nullable: true),
                    thumb_height = table.Column<int>(type: "integer", nullable: true),
                    reject_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    violation = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_title_media", x => x.id);
                    table.CheckConstraint("ck_title_media_kind", "kind IN ('Cover', 'Screenshot')");
                    table.CheckConstraint("ck_title_media_published", "(state IN ('Published', 'Removed')) = (sha256 IS NOT NULL) AND (sha256 IS NULL) = (thumb_sha256 IS NULL) AND (sha256 IS NULL OR (sha256 ~ '^[0-9a-f]{64}$' AND thumb_sha256 ~ '^[0-9a-f]{64}$' AND width > 0 AND height > 0 AND thumb_width > 0 AND thumb_height > 0))");
                    table.CheckConstraint("ck_title_media_rejected", "(state = 'Rejected') = (reject_reason IS NOT NULL)");
                    table.CheckConstraint("ck_title_media_source_bytes", "source_bytes > 0 AND source_bytes <= 10485760");
                    table.CheckConstraint("ck_title_media_source_kind", "source_kind IN ('png', 'jpeg', 'webp')");
                    table.CheckConstraint("ck_title_media_source_sha256", "source_sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_title_media_state", "state IN ('Scanning', 'Published', 'Rejected', 'Removed')");
                    table.CheckConstraint("ck_title_media_violation", "NOT violation OR state = 'Rejected'");
                    table.ForeignKey(
                        name: "fk_title_media_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_title_media_titles_title_id",
                        column: x => x.title_id,
                        principalTable: "titles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_title_media_blob_name",
                table: "title_media",
                column: "blob_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_title_media_developer_id_updated_at",
                table: "title_media",
                columns: new[] { "developer_id", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "ix_title_media_sha256",
                table: "title_media",
                column: "sha256",
                filter: "sha256 IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_title_media_state_updated_at",
                table: "title_media",
                columns: new[] { "state", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "ix_title_media_thumb_sha256",
                table: "title_media",
                column: "thumb_sha256",
                filter: "thumb_sha256 IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_title_media_title_id_state_position",
                table: "title_media",
                columns: new[] { "title_id", "state", "position" });

            migrationBuilder.CreateIndex(
                name: "ux_title_media_cover_published",
                table: "title_media",
                column: "title_id",
                unique: true,
                filter: "kind = 'Cover' AND state = 'Published'");

            migrationBuilder.CreateIndex(
                name: "ux_title_media_cover_scanning",
                table: "title_media",
                column: "title_id",
                unique: true,
                filter: "kind = 'Cover' AND state = 'Scanning'");

            // Media change state but are never removed: no DELETE for the app.
            migrationBuilder.Sql("""
                ALTER TABLE title_media OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE title_media FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE title_media TO freeside_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "title_media");
        }
    }
}
