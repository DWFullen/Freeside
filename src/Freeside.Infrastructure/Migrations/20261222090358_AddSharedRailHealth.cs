using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSharedRailHealth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "rail_breakers",
                columns: table => new
                {
                    rail = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    opened_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failed_trials = table.Column<int>(type: "integer", nullable: false),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_rail_breakers", x => x.rail);
                    table.CheckConstraint("ck_rail_breakers_counts", "failed_trials >= 0 AND generation >= 0");
                });

            migrationBuilder.CreateTable(
                name: "rail_rejections",
                columns: table => new
                {
                    developer_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    rail = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_rail_rejections", x => new { x.developer_id, x.rail });
                });

            // Breakers change state in place; the ledger keeps the history (#137).
            migrationBuilder.Sql("""
                ALTER TABLE rail_breakers OWNER TO freeside_migrator;
                ALTER TABLE rail_rejections OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE rail_breakers, rail_rejections FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE rail_breakers, rail_rejections TO freeside_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "rail_breakers");

            migrationBuilder.DropTable(
                name: "rail_rejections");
        }
    }
}
