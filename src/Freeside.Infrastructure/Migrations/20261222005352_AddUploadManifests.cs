using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUploadManifests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "manifest_json",
                table: "build_uploads",
                type: "character varying(16384)",
                maxLength: 16384,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "scan_clean_at",
                table: "build_uploads",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_build_uploads_verified",
                table: "build_uploads",
                sql: "state NOT IN ('Verified', 'Promoted') OR (scan_clean_at IS NOT NULL AND manifest_json IS NOT NULL AND sha256 IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_build_uploads_verified",
                table: "build_uploads");

            migrationBuilder.DropColumn(
                name: "manifest_json",
                table: "build_uploads");

            migrationBuilder.DropColumn(
                name: "scan_clean_at",
                table: "build_uploads");
        }
    }
}
