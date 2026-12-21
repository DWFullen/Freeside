using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddFreeClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "order_line_id",
                table: "entitlements",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AlterColumn<Guid>(
                name: "order_id",
                table: "entitlements",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.CreateIndex(
                name: "ux_entitlements_free_claim",
                table: "entitlements",
                columns: new[] { "holder_kind", "holder_id", "title_id" },
                unique: true,
                filter: "order_id IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_entitlements_order_and_line",
                table: "entitlements",
                sql: "(order_id IS NULL) = (order_line_id IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_entitlements_free_claim",
                table: "entitlements");

            migrationBuilder.DropCheckConstraint(
                name: "ck_entitlements_order_and_line",
                table: "entitlements");

            migrationBuilder.AlterColumn<Guid>(
                name: "order_line_id",
                table: "entitlements",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "order_id",
                table: "entitlements",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
