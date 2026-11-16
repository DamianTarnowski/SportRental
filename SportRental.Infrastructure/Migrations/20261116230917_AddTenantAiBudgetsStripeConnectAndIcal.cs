using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantAiBudgetsStripeConnectAndIcal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "AiDailyBudgetUsd",
                table: "Tenants",
                type: "numeric(12,4)",
                precision: 12,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "AiMonthlyBudgetUsd",
                table: "Tenants",
                type: "numeric(12,4)",
                precision: 12,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IcalFeedVersion",
                table: "Tenants",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<decimal>(
                name: "PlatformFeePercent",
                table: "Tenants",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripeConnectedAccountId",
                table: "Tenants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AiDailyBudgetUsd",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "AiMonthlyBudgetUsd",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "IcalFeedVersion",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "PlatformFeePercent",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "StripeConnectedAccountId",
                table: "Tenants");
        }
    }
}
