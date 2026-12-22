using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRefundSla : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sla_warned_at",
                table: "refund_requests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "struck_at",
                table: "refund_requests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_refund_requests_sla",
                table: "refund_requests",
                column: "due_at",
                filter: "status IN ('Requested', 'Approved') AND eligibility <> 'Discretionary' AND struck_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_refund_requests_strikes",
                table: "refund_requests",
                columns: new[] { "developer_id", "struck_at" },
                filter: "struck_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_refund_requests_sla",
                table: "refund_requests");

            migrationBuilder.DropIndex(
                name: "ix_refund_requests_strikes",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "sla_warned_at",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "struck_at",
                table: "refund_requests");
        }
    }
}
