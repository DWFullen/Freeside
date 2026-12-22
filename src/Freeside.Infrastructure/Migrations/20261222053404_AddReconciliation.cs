using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "reconciliation_drift",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    rail = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    account = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    external_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    order_ref = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    detail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_reconciliation_drift", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "reconciliation_runs",
                columns: table => new
                {
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    invoices = table.Column<int>(type: "integer", nullable: false),
                    drift = table.Column<int>(type: "integer", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_reconciliation_runs", x => x.day);
                });

            migrationBuilder.CreateIndex(
                name: "ix_reconciliation_drift_day_rail_external_id_kind",
                table: "reconciliation_drift",
                columns: new[] { "day", "rail", "external_id", "kind" },
                unique: true);

            migrationBuilder.Sql("ALTER TABLE reconciliation_drift OWNER TO freeside_migrator; REVOKE ALL ON TABLE reconciliation_drift FROM PUBLIC; GRANT SELECT, INSERT ON TABLE reconciliation_drift TO freeside_app;");
            migrationBuilder.Sql("ALTER TABLE reconciliation_runs OWNER TO freeside_migrator; REVOKE ALL ON TABLE reconciliation_runs FROM PUBLIC; GRANT SELECT, INSERT ON TABLE reconciliation_runs TO freeside_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "reconciliation_drift");

            migrationBuilder.DropTable(
                name: "reconciliation_runs");
        }
    }
}
