using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGoodsGuestAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "MarketplaceOrderId",
                table: "GuestOrderAccessTokens",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "SaleOrderId",
                table: "GuestOrderAccessTokens",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GuestOrderAccessTokens_SaleOrderId",
                table: "GuestOrderAccessTokens",
                column: "SaleOrderId");

            migrationBuilder.AddForeignKey(
                name: "FK_GuestOrderAccessTokens_SaleOrders_SaleOrderId",
                table: "GuestOrderAccessTokens",
                column: "SaleOrderId",
                principalTable: "SaleOrders",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_GuestOrderAccessTokens_SaleOrders_SaleOrderId",
                table: "GuestOrderAccessTokens");

            migrationBuilder.DropIndex(
                name: "IX_GuestOrderAccessTokens_SaleOrderId",
                table: "GuestOrderAccessTokens");

            migrationBuilder.DropColumn(
                name: "SaleOrderId",
                table: "GuestOrderAccessTokens");

            migrationBuilder.AlterColumn<Guid>(
                name: "MarketplaceOrderId",
                table: "GuestOrderAccessTokens",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
