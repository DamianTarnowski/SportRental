using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SportRental.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddKsefV2IntegrationAndSellerSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "KsefAcceptedAtUtc",
                table: "Invoices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "KsefEnvironment",
                table: "Invoices",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KsefInvoiceReferenceNumber",
                table: "Invoices",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KsefLastError",
                table: "Invoices",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "KsefLastStatusCode",
                table: "Invoices",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KsefNumber",
                table: "Invoices",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KsefSessionReferenceNumber",
                table: "Invoices",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "KsefStatus",
                table: "Invoices",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "KsefSubmittedAtUtc",
                table: "Invoices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KsefUpoStoragePath",
                table: "Invoices",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerAddress",
                table: "Invoices",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerCity",
                table: "Invoices",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerEmail",
                table: "Invoices",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerName",
                table: "Invoices",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerNip",
                table: "Invoices",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerPhoneNumber",
                table: "Invoices",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerPostalCode",
                table: "Invoices",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "KsefConfigs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Environment = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    EncryptedToken = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    TokenMaskedPreview = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AutoSendOnIssue = table.Column<bool>(type: "boolean", nullable: false),
                    LastConnectionCheckUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastConnectionOk = table.Column<bool>(type: "boolean", nullable: true),
                    LastConnectionMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KsefConfigs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KsefConfigs_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_KsefStatus_KsefSubmittedAtUtc",
                table: "Invoices",
                columns: new[] { "KsefStatus", "KsefSubmittedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Invoices_TenantId_KsefNumber",
                table: "Invoices",
                columns: new[] { "TenantId", "KsefNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_KsefConfigs_TenantId",
                table: "KsefConfigs",
                column: "TenantId",
                unique: true);

            // Best-effort backfill niezmiennego snapshotu sprzedawcy dla istniejących faktur sprzed migracji
            migrationBuilder.Sql("""
                UPDATE "Invoices" AS i
                SET "SellerName" = c."Name",
                    "SellerNip" = c."NIP",
                    "SellerAddress" = c."Address",
                    "SellerPostalCode" = c."PostalCode",
                    "SellerCity" = c."City",
                    "SellerEmail" = c."Email",
                    "SellerPhoneNumber" = c."PhoneNumber"
                FROM "CompanyInfos" AS c
                WHERE i."TenantId" = c."TenantId"
                  AND i."SellerName" IS NULL
                  AND i."SellerNip" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KsefConfigs");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_KsefStatus_KsefSubmittedAtUtc",
                table: "Invoices");

            migrationBuilder.DropIndex(
                name: "IX_Invoices_TenantId_KsefNumber",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefAcceptedAtUtc",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefEnvironment",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefInvoiceReferenceNumber",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefLastError",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefLastStatusCode",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefNumber",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefSessionReferenceNumber",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefStatus",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefSubmittedAtUtc",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "KsefUpoStoragePath",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "SellerAddress",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "SellerCity",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "SellerEmail",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "SellerName",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "SellerNip",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "SellerPhoneNumber",
                table: "Invoices");

            migrationBuilder.DropColumn(
                name: "SellerPostalCode",
                table: "Invoices");
        }
    }
}
