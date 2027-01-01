using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReservePaymentAttempt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PendingPaymentKey",
                table: "Orders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingScenario",
                table: "Orders",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Order_PendingPayment",
                table: "Orders",
                sql: "(PendingPaymentKey IS NULL AND PendingScenario IS NULL) OR (PendingPaymentKey IS NOT NULL AND PendingScenario IS NOT NULL AND Status = 'PendingPayment')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Order_PendingPayment",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PendingPaymentKey",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PendingScenario",
                table: "Orders");
        }
    }
}
