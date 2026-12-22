using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOperatorReviews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "review_resolutions",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    operator_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_review_resolutions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "title_review_samples",
                columns: table => new
                {
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sampled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_title_review_samples", x => x.title_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_review_resolutions_kind_key",
                table: "review_resolutions",
                columns: new[] { "kind", "key" },
                unique: true);

            migrationBuilder.Sql("ALTER TABLE review_resolutions OWNER TO freeside_migrator; REVOKE ALL ON TABLE review_resolutions FROM PUBLIC; GRANT SELECT, INSERT ON TABLE review_resolutions TO freeside_app;");
            migrationBuilder.Sql("ALTER TABLE title_review_samples OWNER TO freeside_migrator; REVOKE ALL ON TABLE title_review_samples FROM PUBLIC; GRANT SELECT, INSERT ON TABLE title_review_samples TO freeside_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "review_resolutions");

            migrationBuilder.DropTable(
                name: "title_review_samples");
        }
    }
}
