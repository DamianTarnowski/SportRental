using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class HardeningIndexesAndTokenProtection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "RefreshToken",
                table: "GoogleCalendarConfigs",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(512)",
                oldMaxLength: 512);

            migrationBuilder.CreateIndex(
                name: "IX_Rentals_TenantId_PaymentStatus",
                table: "Rentals",
                columns: new[] { "TenantId", "PaymentStatus" });

            migrationBuilder.CreateIndex(
                name: "IX_Rentals_TenantId_Status_EndDateUtc",
                table: "Rentals",
                columns: new[] { "TenantId", "Status", "EndDateUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Products_TenantId_IsActive_DailyPrice",
                table: "Products",
                columns: new[] { "TenantId", "IsActive", "DailyPrice" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Rentals_TenantId_PaymentStatus",
                table: "Rentals");

            migrationBuilder.DropIndex(
                name: "IX_Rentals_TenantId_Status_EndDateUtc",
                table: "Rentals");

            migrationBuilder.DropIndex(
                name: "IX_Products_TenantId_IsActive_DailyPrice",
                table: "Products");

            migrationBuilder.AlterColumn<string>(
                name: "RefreshToken",
                table: "GoogleCalendarConfigs",
                type: "character varying(512)",
                maxLength: 512,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(2048)",
                oldMaxLength: 2048);
        }
    }
}
