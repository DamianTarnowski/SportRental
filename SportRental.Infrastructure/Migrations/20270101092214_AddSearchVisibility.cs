using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSearchVisibility : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SearchVisible",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SearchPings",
                columns: table => new
                {
                    Path = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SentAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SearchPings", x => x.Path);
                });

            migrationBuilder.CreateTable(
                name: "SearchVisits",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Source = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SearchVisits", x => new { x.TenantId, x.Day, x.Source });
                });

            // Samo otwarcie strony „Godziny pracy” zapisywało dotąd 8:00–20:00 na cały tydzień. Właściciel tego nie potwierdził,
            // więc nie możemy podać tych godzin wyszukiwarkom. Rezerwacje działają bez zmian, bo brak wpisu też znaczy 8:00–20:00.
            migrationBuilder.Sql("""
                DELETE FROM "BusinessHoursSchedules" s
                WHERE s."UpdatedAtUtc" - s."CreatedAtUtc" < interval '1 second'
                  AND (SELECT count(*) FROM "BusinessHoursDays" d WHERE d."ScheduleId" = s."Id"
                       AND NOT d."IsClosed" AND d."OpenFrom" = time '08:00' AND d."OpenTo" = time '20:00') = 7;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SearchPings");

            migrationBuilder.DropTable(
                name: "SearchVisits");

            migrationBuilder.DropColumn(
                name: "SearchVisible",
                table: "Tenants");
        }
    }
}
