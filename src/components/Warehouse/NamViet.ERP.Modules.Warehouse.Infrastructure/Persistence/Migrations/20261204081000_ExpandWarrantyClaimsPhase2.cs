using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ExpandWarrantyClaimsPhase2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "AffectedQuantity",
                schema: "warehouse",
                table: "purchase_warranty_claims",
                type: "numeric(18,4)",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ExpectedReturnDate",
                schema: "warehouse",
                table: "purchase_warranty_claims",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Resolution",
                schema: "warehouse",
                table: "purchase_warranty_claims",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolutionNote",
                schema: "warehouse",
                table: "purchase_warranty_claims",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "SentToSupplierDate",
                schema: "warehouse",
                table: "purchase_warranty_claims",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SerialNumber",
                schema: "warehouse",
                table: "purchase_warranty_claims",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SupplierContact",
                schema: "warehouse",
                table: "purchase_warranty_claims",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "purchase_warranty_claim_attachments",
                schema: "warehouse",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    StorageKey = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    UploadedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    UploadedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_purchase_warranty_claim_attachments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_purchase_warranty_claim_attachments_purchase_warranty_claim~",
                        column: x => x.ClaimId,
                        principalSchema: "warehouse",
                        principalTable: "purchase_warranty_claims",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_purchase_warranty_claim_attachments_ClaimId",
                schema: "warehouse",
                table: "purchase_warranty_claim_attachments",
                column: "ClaimId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "purchase_warranty_claim_attachments",
                schema: "warehouse");

            migrationBuilder.DropColumn(
                name: "AffectedQuantity",
                schema: "warehouse",
                table: "purchase_warranty_claims");

            migrationBuilder.DropColumn(
                name: "ExpectedReturnDate",
                schema: "warehouse",
                table: "purchase_warranty_claims");

            migrationBuilder.DropColumn(
                name: "Resolution",
                schema: "warehouse",
                table: "purchase_warranty_claims");

            migrationBuilder.DropColumn(
                name: "ResolutionNote",
                schema: "warehouse",
                table: "purchase_warranty_claims");

            migrationBuilder.DropColumn(
                name: "SentToSupplierDate",
                schema: "warehouse",
                table: "purchase_warranty_claims");

            migrationBuilder.DropColumn(
                name: "SerialNumber",
                schema: "warehouse",
                table: "purchase_warranty_claims");

            migrationBuilder.DropColumn(
                name: "SupplierContact",
                schema: "warehouse",
                table: "purchase_warranty_claims");
        }
    }
}
