using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Freeside.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRefundExecution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "approved_at",
                table: "refund_requests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "completed_at",
                table: "refund_requests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "confirm_by",
                table: "refund_requests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "decline_reason",
                table: "refund_requests",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "disputed",
                table: "refund_requests",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "paid_invoice",
                table: "refund_requests",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "proof",
                table: "refund_requests",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "proof_kind",
                table: "refund_requests",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sent_at",
                table: "refund_requests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_refund_requests_confirm_by",
                table: "refund_requests",
                column: "confirm_by",
                filter: "status = 'Sent' AND NOT disputed");

            migrationBuilder.CreateIndex(
                name: "ux_refund_requests_proof",
                table: "refund_requests",
                column: "proof",
                unique: true,
                filter: "proof IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_refund_requests_proof_kind",
                table: "refund_requests",
                sql: "proof_kind IS NULL OR proof_kind IN ('OnchainTransaction', 'LightningPreimage')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_refund_requests_sent_has_proof",
                table: "refund_requests",
                sql: "status IN ('Requested', 'Approved', 'Declined') OR (proof IS NOT NULL AND sent_at IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_refund_requests_confirm_by",
                table: "refund_requests");

            migrationBuilder.DropIndex(
                name: "ux_refund_requests_proof",
                table: "refund_requests");

            migrationBuilder.DropCheckConstraint(
                name: "ck_refund_requests_proof_kind",
                table: "refund_requests");

            migrationBuilder.DropCheckConstraint(
                name: "ck_refund_requests_sent_has_proof",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "approved_at",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "completed_at",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "confirm_by",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "decline_reason",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "disputed",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "paid_invoice",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "proof",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "proof_kind",
                table: "refund_requests");

            migrationBuilder.DropColumn(
                name: "sent_at",
                table: "refund_requests");
        }
    }
}
