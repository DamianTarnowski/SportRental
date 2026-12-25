using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RecordDamageSettlements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "DamagePayment_Amount",
                table: "Rentals",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "DamagePayment_Id",
                table: "Rentals",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DamagePayment_Method",
                table: "Rentals",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DamagePayment_PaidAtUtc",
                table: "Rentals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DepositAppliedToDamage",
                table: "Rentals",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Rentals_DamageReceipt",
                table: "Rentals",
                sql: "(\"DamagePayment_Id\" IS NULL AND \"DamagePayment_Amount\" IS NULL AND\n \"DamagePayment_Method\" IS NULL AND \"DamagePayment_PaidAtUtc\" IS NULL)\nOR\n(\"DamagePayment_Id\" IS NOT NULL AND \"DamagePayment_Amount\" IS NOT NULL AND \"DamagePayment_Amount\" > 0 AND\n \"DamagePayment_Method\" IS NOT NULL AND \"DamagePayment_PaidAtUtc\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $rollback$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "Rentals"
                        WHERE "DamagePayment_Id" IS NOT NULL OR "DepositAppliedToDamage" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Preserve damage settlements and deposit allocations before rollback.';
                    END IF;
                END;
                $rollback$;
                """);
            migrationBuilder.DropCheckConstraint(
                name: "CK_Rentals_DamageReceipt",
                table: "Rentals");

            migrationBuilder.DropColumn(
                name: "DamagePayment_Amount",
                table: "Rentals");

            migrationBuilder.DropColumn(
                name: "DamagePayment_Id",
                table: "Rentals");

            migrationBuilder.DropColumn(
                name: "DamagePayment_Method",
                table: "Rentals");

            migrationBuilder.DropColumn(
                name: "DamagePayment_PaidAtUtc",
                table: "Rentals");

            migrationBuilder.DropColumn(
                name: "DepositAppliedToDamage",
                table: "Rentals");
        }
    }
}
