using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDmcaNotices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dmca_notices",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    complainant_name = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    complainant_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    complainant_contact = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    work = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    material = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    signature = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    counter_name = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    counter_contact = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    counter_statement = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    counter_signature = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    reinstate_after = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dmca_notices", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dmca_notices_developer_id_received_at",
                table: "dmca_notices",
                columns: new[] { "developer_id", "received_at" });

            migrationBuilder.CreateIndex(
                name: "ix_dmca_notices_title_id_status",
                table: "dmca_notices",
                columns: new[] { "title_id", "status" });

            migrationBuilder.Sql("ALTER TABLE dmca_notices OWNER TO freeside_migrator; REVOKE ALL ON TABLE dmca_notices FROM PUBLIC; GRANT SELECT, INSERT, UPDATE ON TABLE dmca_notices TO freeside_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dmca_notices");
        }
    }
}
