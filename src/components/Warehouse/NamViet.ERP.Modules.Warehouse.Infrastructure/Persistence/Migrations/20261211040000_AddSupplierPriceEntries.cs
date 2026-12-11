using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations;

[DbContext(typeof(WarehouseDbContext))]
[Migration("20261211040000_AddSupplierPriceEntries")]
public class AddSupplierPriceEntries : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "supplier_price_entries",
            schema: "warehouse",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MaterialCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                MaterialName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                SupplierId = table.Column<int>(type: "integer", nullable: true),
                SupplierName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                Unit = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                KgPerUnit = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                UnitPrice = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                Currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false, defaultValue: "VND"),
                VatIncluded = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                VatRate = table.Column<decimal>(type: "numeric(5,2)", nullable: true),
                MinQty = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                LeadTimeDays = table.Column<int>(type: "integer", nullable: true),
                ValidFrom = table.Column<DateOnly>(type: "date", nullable: false),
                ValidTo = table.Column<DateOnly>(type: "date", nullable: true),
                Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Source = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                RejectReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                PriceDeviationReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                CreatedById = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                ApprovedById = table.Column<Guid>(type: "uuid", nullable: true),
                ApprovedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                ApprovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_supplier_price_entries", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_supplier_price_entries_MaterialCode",
            schema: "warehouse",
            table: "supplier_price_entries",
            column: "MaterialCode");

        migrationBuilder.CreateIndex(
            name: "IX_supplier_price_entries_Status",
            schema: "warehouse",
            table: "supplier_price_entries",
            column: "Status");

        migrationBuilder.CreateIndex(
            name: "IX_supplier_price_entries_SupplierId",
            schema: "warehouse",
            table: "supplier_price_entries",
            column: "SupplierId");

        migrationBuilder.CreateIndex(
            name: "IX_supplier_price_entries_SupplierId_MaterialCode_Unit_Status",
            schema: "warehouse",
            table: "supplier_price_entries",
            columns: new[] { "SupplierId", "MaterialCode", "Unit", "Status" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "supplier_price_entries",
            schema: "warehouse");
    }
}
