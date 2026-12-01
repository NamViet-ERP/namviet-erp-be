using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchasePaymentVatFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "PreVatAmount",
                schema: "warehouse",
                table: "purchase_payments",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "VatAmount",
                schema: "warehouse",
                table: "purchase_payments",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "VatPercent",
                schema: "warehouse",
                table: "purchase_payments",
                type: "numeric(5,2)",
                nullable: true);

            migrationBuilder.Sql(
                """UPDATE warehouse.purchase_payments SET "PreVatAmount" = "Amount" WHERE "PreVatAmount" = 0 AND "Amount" > 0;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PreVatAmount",
                schema: "warehouse",
                table: "purchase_payments");

            migrationBuilder.DropColumn(
                name: "VatAmount",
                schema: "warehouse",
                table: "purchase_payments");

            migrationBuilder.DropColumn(
                name: "VatPercent",
                schema: "warehouse",
                table: "purchase_payments");
        }
    }
}
