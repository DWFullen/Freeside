using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCatalogSearch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // array_to_string is only STABLE, and generated columns need IMMUTABLE. Joining text
            // with a space never depends on settings, so this wrapper is safe to mark immutable.
            migrationBuilder.Sql("""
                CREATE FUNCTION catalog_tags_text(tags text[]) RETURNS text
                LANGUAGE sql IMMUTABLE PARALLEL SAFE
                RETURN pg_catalog.array_to_string(tags, ' ');
                """);

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_vector",
                table: "titles",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "setweight(to_tsvector('english', name), 'A') || setweight(to_tsvector('english', catalog_tags_text(tags)), 'B') || setweight(to_tsvector('english', coalesce(summary, '')), 'B') || setweight(to_tsvector('english', coalesce(description, '')), 'C')",
                stored: true);

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_vector",
                table: "developers",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "setweight(to_tsvector('english', display_name), 'B')",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "ix_titles_search_vector",
                table: "titles",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_developers_search_vector",
                table: "developers",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "gin");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_titles_search_vector",
                table: "titles");

            migrationBuilder.DropIndex(
                name: "ix_developers_search_vector",
                table: "developers");

            migrationBuilder.DropColumn(
                name: "search_vector",
                table: "titles");

            migrationBuilder.DropColumn(
                name: "search_vector",
                table: "developers");

            migrationBuilder.Sql("DROP FUNCTION catalog_tags_text(text[]);");
        }
    }
}
