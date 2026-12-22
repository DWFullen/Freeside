using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDeveloperApplications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "developer_applications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    site = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    site_token = table.Column<string>(type: "character(32)", fixedLength: true, maxLength: 32, nullable: false),
                    site_verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    agreement_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    agreement_accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    decision_note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    review_reasons = table.Column<string[]>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_developer_applications", x => x.id);
                    table.CheckConstraint("ck_developer_applications_approved", "status <> 'Approved' OR developer_id IS NOT NULL");
                    table.CheckConstraint("ck_developer_applications_status", "status IN ('Open', 'InReview', 'Approved', 'Rejected')");
                    table.CheckConstraint("ck_developer_applications_submitted", "status = 'Open' OR (submitted_at IS NOT NULL AND site_verified_at IS NOT NULL AND agreement_accepted_at IS NOT NULL)");
                    table.ForeignKey(
                        name: "fk_developer_applications_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_developer_applications_users_account_id",
                        column: x => x.account_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
        });

            migrationBuilder.CreateIndex(
                name: "ix_developer_applications_developer_id",
                table: "developer_applications",
                column: "developer_id");

            migrationBuilder.CreateIndex(
                name: "ix_developer_applications_review",
                table: "developer_applications",
                column: "submitted_at",
                filter: "status = 'InReview'");

            migrationBuilder.CreateIndex(
                name: "ux_developer_applications_account_live",
                table: "developer_applications",
                column: "account_id",
                unique: true,
                filter: "status IN ('Open', 'InReview')");

            migrationBuilder.Sql("ALTER TABLE developer_applications OWNER TO freeside_migrator; REVOKE ALL ON TABLE developer_applications FROM PUBLIC; GRANT SELECT, INSERT, UPDATE ON TABLE developer_applications TO freeside_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "developer_applications");
        }
    }
}
