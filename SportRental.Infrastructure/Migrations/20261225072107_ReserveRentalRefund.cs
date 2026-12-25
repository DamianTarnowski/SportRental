using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReserveRentalRefund : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PendingRefund",
                table: "Rentals",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "Rentals" WHERE "PendingRefund" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Reconcile pending rental refunds before removing their references.';
                    END IF;
                END;
                $rollback$;
                """);
            migrationBuilder.DropColumn(
                name: "PendingRefund",
                table: "Rentals");
        }
    }
}
