using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddShopAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SetupHiddenAtUtc",
                table: "Tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ShopNotifiedAtUtc",
                table: "Rentals",
                type: "timestamp with time zone",
                nullable: true);

            // O dotychczasowych rezerwacjach sklep już wie. Bez tego ponowne otwarcie starego potwierdzenia wysłałoby mu mail jak o nowej.
            migrationBuilder.Sql("UPDATE \"Rentals\" SET \"ShopNotifiedAtUtc\" = \"CreatedAtUtc\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SetupHiddenAtUtc",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ShopNotifiedAtUtc",
                table: "Rentals");
        }
    }
}
