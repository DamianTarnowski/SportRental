using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUniqueInvoiceTenantRentalIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Bezpieczna deduplikacja na wypadek historycznych duplikatów (zostaje najwcześniejsza faktura dla danego wynajmu)
            migrationBuilder.Sql("""
                DELETE FROM "Invoices" i
                USING (
                    SELECT "Id",
                           ROW_NUMBER() OVER (
                               PARTITION BY "TenantId", "RentalId"
                               ORDER BY "IssuedAtUtc" ASC, "Id" ASC
                           ) AS rn
                    FROM "Invoices"
                ) dup
                WHERE i."Id" = dup."Id" AND dup.rn > 1;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantId_RentalId",
                table: "Invoices",
                columns: new[] { "TenantId", "RentalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantId_RentalId",
                table: "Invoices");
        }
    }
}
