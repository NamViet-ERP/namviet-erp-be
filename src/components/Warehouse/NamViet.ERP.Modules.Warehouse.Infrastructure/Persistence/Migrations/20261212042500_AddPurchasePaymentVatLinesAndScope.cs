using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchasePaymentVatLinesAndScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "VatLinesJson",
                schema: "warehouse",
                table: "purchase_payments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VatScope",
                schema: "warehouse",
                table: "purchase_payments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "stage");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VatLinesJson",
                schema: "warehouse",
                table: "purchase_payments");

            migrationBuilder.DropColumn(
                name: "VatScope",
                schema: "warehouse",
                table: "purchase_payments");
        }
    }
}
