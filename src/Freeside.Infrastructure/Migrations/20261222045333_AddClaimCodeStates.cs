using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddClaimCodeStates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "claim_code_states",
                columns: table => new
                {
                    token_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    replaced_by = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_claim_code_states", x => x.token_hash);
                    table.CheckConstraint("ck_claim_code_states_state", "state IN ('Attached', 'Replaced')");
                    table.CheckConstraint("ck_claim_code_states_target", "(state = 'Attached' AND account_id IS NOT NULL AND replaced_by IS NULL) OR (state = 'Replaced' AND replaced_by IS NOT NULL AND account_id IS NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "ix_claim_code_states_account_id",
                table: "claim_code_states",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "ix_claim_code_states_replaced_by",
                table: "claim_code_states",
                column: "replaced_by");

            // Insert-only: a code is consumed once and the row never changes (#98).
            migrationBuilder.Sql("ALTER TABLE claim_code_states OWNER TO freeside_migrator; REVOKE ALL ON TABLE claim_code_states FROM PUBLIC; GRANT SELECT, INSERT ON TABLE claim_code_states TO freeside_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "claim_code_states");
        }
    }
}
