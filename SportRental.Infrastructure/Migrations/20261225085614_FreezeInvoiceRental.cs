using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FreezeInvoiceRental : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RentalSnapshot",
                table: "Invoices",
                type: "jsonb",
                nullable: true);

            // Both the literal regular expression and the ordering match the
            // lookup in InvoiceService, including numbers after 9999.
            migrationBuilder.Sql("""
                CREATE INDEX "IX_Invoices_Tenant_Series_Serial" ON "Invoices"
                    ("TenantId", (left("Number", 8)),
                    ((substring("Number" FROM '^FV/[0-9]{4}/([0-9]{1,18})$'))::bigint) DESC NULLS LAST);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "Invoices" WHERE "RentalSnapshot" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Preserve issued invoice details before removing their snapshots.';
                    END IF;
                END;
                $rollback$;
                """);
            migrationBuilder.Sql("""DROP INDEX "IX_Invoices_Tenant_Series_Serial";""");
            migrationBuilder.DropColumn(
                name: "RentalSnapshot",
                table: "Invoices");
        }
    }
}
