using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOperatorTakedowns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "artifact_blocks",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    artifact_sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    build_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    operator_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_artifact_blocks", x => x.id);
                    table.CheckConstraint("ck_artifact_blocks_action", "action IN ('Placed', 'Lifted')");
                    table.CheckConstraint("ck_artifact_blocks_code", "(action = 'Placed' AND code IN ('ConfirmedScanHit', 'ConfirmedReport')) OR (action = 'Lifted' AND code IS NULL)");
                    table.ForeignKey(
                        name: "fk_artifact_blocks_builds_build_id",
                        column: x => x.build_id,
                        principalTable: "builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "title_holds",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    operator_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_title_holds", x => x.id);
                    table.CheckConstraint("ck_title_holds_action", "action IN ('Placed', 'Lifted')");
                    table.ForeignKey(
                        name: "fk_title_holds_titles_title_id",
                        column: x => x.title_id,
                        principalTable: "titles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_artifact_blocks_artifact_sha256_id",
                table: "artifact_blocks",
                columns: new[] { "artifact_sha256", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_artifact_blocks_build_id",
                table: "artifact_blocks",
                column: "build_id");

            migrationBuilder.CreateIndex(
                name: "ix_title_holds_title_id_id",
                table: "title_holds",
                columns: new[] { "title_id", "id" });

            // Insert-only for the app (ADR 0016): history of holds and blocks is never rewritten.
            migrationBuilder.Sql("ALTER TABLE title_holds OWNER TO freeside_migrator; REVOKE ALL ON TABLE title_holds FROM PUBLIC; GRANT SELECT, INSERT ON TABLE title_holds TO freeside_app;");
            migrationBuilder.Sql("ALTER TABLE artifact_blocks OWNER TO freeside_migrator; REVOKE ALL ON TABLE artifact_blocks FROM PUBLIC; GRANT SELECT, INSERT ON TABLE artifact_blocks TO freeside_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "artifact_blocks");

            migrationBuilder.DropTable(
                name: "title_holds");
        }
    }
}
