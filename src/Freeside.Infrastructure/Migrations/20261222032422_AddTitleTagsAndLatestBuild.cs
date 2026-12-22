using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTitleTagsAndLatestBuild : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "latest_build_at",
                table: "titles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "tags",
                table: "titles",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            migrationBuilder.CreateIndex(
                name: "ix_titles_listed_latest_build_at",
                table: "titles",
                column: "latest_build_at",
                filter: "status = 'Listed'");

            migrationBuilder.CreateIndex(
                name: "ix_titles_tags",
                table: "titles",
                column: "tags")
                .Annotation("Npgsql:IndexMethod", "gin");

            // Titles that already have builds start with their newest one.
            migrationBuilder.Sql("UPDATE titles t SET latest_build_at = b.latest FROM (SELECT title_id, max(created_at) AS latest FROM builds GROUP BY title_id) b WHERE b.title_id = t.id;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_titles_listed_latest_build_at",
                table: "titles");

            migrationBuilder.DropIndex(
                name: "ix_titles_tags",
                table: "titles");

            migrationBuilder.DropColumn(
                name: "latest_build_at",
                table: "titles");

            migrationBuilder.DropColumn(
                name: "tags",
                table: "titles");
        }
    }
}
