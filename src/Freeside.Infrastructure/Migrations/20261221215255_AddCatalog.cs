using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "developers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_developers", x => x.id);
                    table.CheckConstraint("ck_developers_slug", "slug ~ '^[a-z0-9]+(-[a-z0-9]+)*$' AND char_length(slug) BETWEEN 3 AND 40");
                    table.CheckConstraint("ck_developers_status", "status IN ('Active', 'Paused', 'Closed')");
                    table.ForeignKey(
                        name: "fk_developers_users_account_id",
                        column: x => x.account_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "storefronts",
                columns: table => new
                {
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tagline = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: true),
                    about = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: true),
                    accent_color = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_storefronts", x => x.developer_id);
                    table.CheckConstraint("ck_storefronts_accent_color", "accent_color ~ '^#[0-9a-f]{6}$'");
                    table.ForeignKey(
                        name: "fk_storefronts_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "titles",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    developer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    summary = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    description = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: true),
                    system_requirements = table.Column<string>(type: "character varying(5000)", maxLength: 5000, nullable: true),
                    classification = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    first_listed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    content_descriptors = table.Column<string[]>(type: "text[]", nullable: false),
                    price_amount = table.Column<long>(type: "bigint", nullable: true),
                    price_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    price_suggested = table.Column<long>(type: "bigint", nullable: true),
                    price_unit = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_titles", x => x.id);
                    table.CheckConstraint("ck_titles_classification", "classification IN ('General', 'Mature', 'Adult')");
                    table.CheckConstraint("ck_titles_listed_has_price", "status IN ('Draft', 'Delisted') OR price_kind IS NOT NULL");
                    table.CheckConstraint("ck_titles_price", "(price_kind IS NULL AND price_unit IS NULL AND price_amount IS NULL AND price_suggested IS NULL)\nOR (price_kind = 'Free' AND price_unit IS NULL AND price_amount IS NULL AND price_suggested IS NULL)\nOR (price_kind = 'Fixed' AND price_unit IS NOT NULL AND price_amount IS NOT NULL AND price_suggested IS NULL)\nOR (price_kind = 'PayWhatYouWant' AND price_unit IS NOT NULL AND price_amount IS NOT NULL AND price_suggested >= price_amount)");
                    table.CheckConstraint("ck_titles_price_minimum", "price_amount > 0 AND (price_unit <> 'UsdCents' OR price_amount >= 100)");
                    table.CheckConstraint("ck_titles_slug", "slug ~ '^[a-z0-9]+(-[a-z0-9]+)*$' AND char_length(slug) BETWEEN 3 AND 40");
                    table.CheckConstraint("ck_titles_status", "status IN ('Draft', 'Held', 'Listed', 'Delisted')");
                    table.ForeignKey(
                        name: "fk_titles_developers_developer_id",
                        column: x => x.developer_id,
                        principalTable: "developers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "builds",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    title_id = table.Column<Guid>(type: "uuid", nullable: false),
                    os = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    artifact_sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_builds", x => x.id);
                    table.CheckConstraint("ck_builds_artifact_sha256", "artifact_sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_builds_os", "os IN ('Windows', 'MacOS', 'Linux')");
                    table.CheckConstraint("ck_builds_size_bytes", "size_bytes > 0");
                    table.ForeignKey(
                        name: "fk_builds_titles_title_id",
                        column: x => x.title_id,
                        principalTable: "titles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ux_builds_title_id_os_version",
                table: "builds",
                columns: new[] { "title_id", "os", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_developers_account_id",
                table: "developers",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "ux_developers_slug",
                table: "developers",
                column: "slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_titles_listed_first_listed_at",
                table: "titles",
                column: "first_listed_at",
                filter: "status = 'Listed'");

            migrationBuilder.CreateIndex(
                name: "ux_titles_developer_id_slug",
                table: "titles",
                columns: new[] { "developer_id", "slug" },
                unique: true);

            // Delisting, pausing or closing never removes a build (project.md P3). The app role
            // gets no DELETE on any catalog table, and builds are immutable (AGENTS.md §5.2):
            // triggers reject UPDATE, DELETE and TRUNCATE on them for everyone, the owner included.
            migrationBuilder.Sql("""
                ALTER TABLE developers OWNER TO freeside_migrator;
                ALTER TABLE storefronts OWNER TO freeside_migrator;
                ALTER TABLE titles OWNER TO freeside_migrator;
                ALTER TABLE builds OWNER TO freeside_migrator;
                REVOKE ALL ON TABLE developers, storefronts, titles, builds FROM PUBLIC;
                GRANT SELECT, INSERT, UPDATE ON TABLE developers, storefronts, titles TO freeside_app;
                GRANT SELECT, INSERT ON TABLE builds TO freeside_app;

                CREATE FUNCTION builds_reject_change() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'builds are immutable: % is not allowed', TG_OP
                        USING ERRCODE = 'restrict_violation';
                END
                $$;
                ALTER FUNCTION builds_reject_change() OWNER TO freeside_migrator;

                CREATE TRIGGER builds_no_update_or_delete
                    BEFORE UPDATE OR DELETE ON builds
                    FOR EACH ROW EXECUTE FUNCTION builds_reject_change();
                CREATE TRIGGER builds_no_truncate
                    BEFORE TRUNCATE ON builds
                    FOR EACH STATEMENT EXECUTE FUNCTION builds_reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "builds");

            migrationBuilder.DropTable(
                name: "storefronts");

            migrationBuilder.DropTable(
                name: "titles");

            migrationBuilder.DropTable(
                name: "developers");

            migrationBuilder.Sql("DROP FUNCTION builds_reject_change();");
        }
    }
}
