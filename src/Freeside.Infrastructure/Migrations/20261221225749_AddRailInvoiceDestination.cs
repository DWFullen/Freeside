using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRailInvoiceDestination : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "destination",
                table: "rail_invoices",
                type: "character varying(4096)",
                maxLength: 4096,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "expires_at",
                table: "rail_invoices",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "destination",
                table: "rail_invoices");

            migrationBuilder.DropColumn(
                name: "expires_at",
                table: "rail_invoices");
        }
    }
}
