using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations;

[DbContext(typeof(WarehouseDbContext))]
[Migration("20261211070000_AddWarehouseTransactionItemKgPerUnit")]
public class AddWarehouseTransactionItemKgPerUnit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>(
            name: "KgPerUnit",
            schema: "warehouse",
            table: "warehouse_transaction_items",
            type: "numeric(18,4)",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "KgPerUnit",
            schema: "warehouse",
            table: "warehouse_transaction_items");
    }
}
