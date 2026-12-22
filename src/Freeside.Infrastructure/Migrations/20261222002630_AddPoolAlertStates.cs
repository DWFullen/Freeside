using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPoolAlertStates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pool_alert_states",
                columns: table => new
                {
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    level = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pool_alert_states", x => x.developer_id);
                    table.CheckConstraint("ck_pool_alert_states_level", "level IN ('Healthy', 'Half', 'Low', 'Empty')");
                    table.ForeignKey(
                        name: "fk_pool_alert_states_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.Sql("""
                ALTER TABLE pool_alert_states OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE pool_alert_states FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE pool_alert_states TO freeside_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pool_alert_states");
        }
    }
}
