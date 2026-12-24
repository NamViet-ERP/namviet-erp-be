using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UpgradeWmsPurchasingAndInvoicing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExportPurpose",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "InvoicedAt",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "InvoicedById",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InvoicedByName",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsInvoiced",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "GeneralIssuedQty",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.Sql("""
                UPDATE warehouse.warehouses
                SET "Name" = 'Kho tồn', "Group" = 'Kho tồn'
                WHERE "Id" = 'wh-general' OR "Name" ILIKE '%Kho trung tâm%' OR "Name" ILIKE '%Vật tư chính%';

                UPDATE warehouse.warehouses
                SET "Name" = 'Kho vật tư phụ', "Group" = 'Kho vật tư phụ'
                WHERE "Id" = 'wh-factory' OR "Name" ILIKE '%Kho Nhà máy%';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExportPurpose",
                schema: "warehouse",
                table: "warehouse_transactions");

            migrationBuilder.DropColumn(
                name: "InvoicedAt",
                schema: "warehouse",
                table: "warehouse_transactions");

            migrationBuilder.DropColumn(
                name: "InvoicedById",
                schema: "warehouse",
                table: "warehouse_transactions");

            migrationBuilder.DropColumn(
                name: "InvoicedByName",
                schema: "warehouse",
                table: "warehouse_transactions");

            migrationBuilder.DropColumn(
                name: "IsInvoiced",
                schema: "warehouse",
                table: "warehouse_transactions");

            migrationBuilder.DropColumn(
                name: "GeneralIssuedQty",
                schema: "warehouse",
                table: "purchase_plan_lines");
        }
    }
}
