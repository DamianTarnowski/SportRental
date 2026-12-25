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
            migrationBuilder.DropColumn(
                name: "RentalSnapshot",
                table: "Invoices");
        }
    }
}
