using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BindCheckoutAndHoldRebooking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderAttemptAtUtc",
                table: "CheckoutSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CheckoutSessionId",
                table: "ReservationHolds",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RebookOperationId",
                table: "ReservationHolds",
                type: "uuid",
                nullable: true);

            // Carry forward active checkout reservations only. Ignore unrelated
            // values elsewhere in the payload and tolerate older malformed rows.
            migrationBuilder.Sql("""
                WITH pending AS (
                    SELECT "Id", "CreatedAtUtc", "ExpiresAtUtc",
                           CASE WHEN "PayloadJson" IS JSON OBJECT THEN "PayloadJson"::json END AS payload
                    FROM "CheckoutSessions"
                    WHERE NOT "IsProcessed" AND "ExpiresAtUtc" > now()
                ), claims AS (
                    SELECT DISTINCT ON (lower(item.id)) lower(item.id) AS hold_id,
                           p."Id" AS checkout_id, p."ExpiresAtUtc" AS expires
                    FROM pending AS p
                    CROSS JOIN LATERAL json_array_elements_text(
                        CASE WHEN json_typeof(p.payload -> 'HoldIds') = 'array'
                             THEN p.payload -> 'HoldIds'
                             WHEN json_typeof(p.payload -> 'holdIds') = 'array'
                             THEN p.payload -> 'holdIds'
                             ELSE '[]'::json END
                    ) AS item(id)
                    ORDER BY lower(item.id), p."CreatedAtUtc" DESC, p."Id"
                )
                UPDATE "ReservationHolds" AS h
                SET "CheckoutSessionId" = c.checkout_id,
                    "ExpiresAtUtc" = greatest(h."ExpiresAtUtc", c.expires)
                FROM claims AS c
                WHERE h."Id"::text = c.hold_id AND h."ExpiresAtUtc" > now()
                """);

            migrationBuilder.CreateIndex(
                name: "IX_ReservationHolds_CheckoutSessionId",
                table: "ReservationHolds",
                column: "CheckoutSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_ReservationHolds_RebookOperationId_ProductId",
                table: "ReservationHolds",
                columns: new[] { "RebookOperationId", "ProductId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ReservationHolds_CheckoutSessions_CheckoutSessionId",
                table: "ReservationHolds",
                column: "CheckoutSessionId",
                principalTable: "CheckoutSessions",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProviderAttemptAtUtc",
                table: "CheckoutSessions");

            migrationBuilder.DropForeignKey(
                name: "FK_ReservationHolds_CheckoutSessions_CheckoutSessionId",
                table: "ReservationHolds");

            migrationBuilder.DropIndex(
                name: "IX_ReservationHolds_CheckoutSessionId",
                table: "ReservationHolds");

            migrationBuilder.DropIndex(
                name: "IX_ReservationHolds_RebookOperationId_ProductId",
                table: "ReservationHolds");

            migrationBuilder.DropColumn(
                name: "CheckoutSessionId",
                table: "ReservationHolds");

            migrationBuilder.DropColumn(
                name: "RebookOperationId",
                table: "ReservationHolds");
        }
    }
}
