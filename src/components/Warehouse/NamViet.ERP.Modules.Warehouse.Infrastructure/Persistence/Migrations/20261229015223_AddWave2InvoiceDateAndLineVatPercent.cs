using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWave2InvoiceDateAndLineVatPercent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "DnttNumber",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(100)",
                oldMaxLength: 100,
                oldNullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "InvoiceDate",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "VatPercent",
                schema: "warehouse",
                table: "warehouse_transaction_items",
                type: "numeric(5,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "VatPercent",
                schema: "warehouse",
                table: "purchase_order_items",
                type: "numeric(5,2)",
                nullable: false,
                defaultValue: 0m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InvoiceDate",
                schema: "warehouse",
                table: "warehouse_transactions");

            migrationBuilder.DropColumn(
                name: "VatPercent",
                schema: "warehouse",
                table: "warehouse_transaction_items");

            migrationBuilder.DropColumn(
                name: "VatPercent",
                schema: "warehouse",
                table: "purchase_order_items");

            migrationBuilder.AlterColumn<string>(
                name: "DnttNumber",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(200)",
                oldMaxLength: 200,
                oldNullable: true);
        }
    }
}
