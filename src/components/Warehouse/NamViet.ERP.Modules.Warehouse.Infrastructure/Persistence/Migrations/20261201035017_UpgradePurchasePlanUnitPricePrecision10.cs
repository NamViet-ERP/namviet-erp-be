using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UpgradePurchasePlanUnitPricePrecision10 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "SelectedUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(28,10)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(24,6)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "PurchaseUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(28,10)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(24,6)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "ProposalUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(28,10)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(24,6)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "BudgetUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(28,10)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(24,6)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "UnitPrice",
                schema: "warehouse",
                table: "purchase_plan_line_quotes",
                type: "numeric(28,10)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(24,6)",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "SelectedUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(24,6)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(28,10)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "PurchaseUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(24,6)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(28,10)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "ProposalUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(24,6)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(28,10)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "BudgetUnitPrice",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(24,6)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(28,10)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "UnitPrice",
                schema: "warehouse",
                table: "purchase_plan_line_quotes",
                type: "numeric(24,6)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(28,10)",
                oldNullable: true);
        }
    }
}
