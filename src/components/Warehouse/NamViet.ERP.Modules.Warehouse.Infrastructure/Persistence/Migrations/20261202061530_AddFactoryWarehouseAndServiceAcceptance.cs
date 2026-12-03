using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFactoryWarehouseAndServiceAcceptance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsFactoryDirectIssue",
                schema: "warehouse",
                table: "warehouse_transactions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "PurchasePlanLineId",
                schema: "warehouse",
                table: "warehouse_transaction_items",
                type: "integer",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "ProjectCode",
                schema: "warehouse",
                table: "purchase_plans",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(50)",
                oldMaxLength: 50);

            migrationBuilder.AddColumn<string>(
                name: "TargetScope",
                schema: "warehouse",
                table: "purchase_plans",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "project");

            migrationBuilder.AddColumn<string>(
                name: "TargetWarehouseId",
                schema: "warehouse",
                table: "purchase_plans",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "FactoryIssuedQty",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "TargetScope",
                schema: "warehouse",
                table: "purchase_orders",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "project");

            migrationBuilder.AddColumn<string>(
                name: "TargetWarehouseId",
                schema: "warehouse",
                table: "purchase_orders",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "AcceptedServiceQty",
                schema: "warehouse",
                table: "purchase_order_items",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "ServiceAcceptanceNote",
                schema: "warehouse",
                table: "purchase_order_items",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ServiceAcceptedAt",
                schema: "warehouse",
                table: "purchase_order_items",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServiceAcceptedByName",
                schema: "warehouse",
                table: "purchase_order_items",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_warehouse_transaction_items_PurchasePlanLineId",
                schema: "warehouse",
                table: "warehouse_transaction_items",
                column: "PurchasePlanLineId");

            migrationBuilder.CreateIndex(
                name: "IX_purchase_plans_TargetScope",
                schema: "warehouse",
                table: "purchase_plans",
                column: "TargetScope");

            migrationBuilder.CreateIndex(
                name: "IX_purchase_orders_TargetScope",
                schema: "warehouse",
                table: "purchase_orders",
                column: "TargetScope");

            migrationBuilder.AddForeignKey(
                name: "FK_warehouse_transaction_items_purchase_plan_lines_PurchasePla~",
                schema: "warehouse",
                table: "warehouse_transaction_items",
                column: "PurchasePlanLineId",
                principalSchema: "warehouse",
                principalTable: "purchase_plan_lines",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_warehouse_transaction_items_purchase_plan_lines_PurchasePla~",
                schema: "warehouse",
                table: "warehouse_transaction_items");

            migrationBuilder.DropIndex(
                name: "IX_warehouse_transaction_items_PurchasePlanLineId",
                schema: "warehouse",
                table: "warehouse_transaction_items");

            migrationBuilder.DropIndex(
                name: "IX_purchase_plans_TargetScope",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropIndex(
                name: "IX_purchase_orders_TargetScope",
                schema: "warehouse",
                table: "purchase_orders");

            migrationBuilder.DropColumn(
                name: "IsFactoryDirectIssue",
                schema: "warehouse",
                table: "warehouse_transactions");

            migrationBuilder.DropColumn(
                name: "PurchasePlanLineId",
                schema: "warehouse",
                table: "warehouse_transaction_items");

            migrationBuilder.DropColumn(
                name: "TargetScope",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "TargetWarehouseId",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "FactoryIssuedQty",
                schema: "warehouse",
                table: "purchase_plan_lines");

            migrationBuilder.DropColumn(
                name: "TargetScope",
                schema: "warehouse",
                table: "purchase_orders");

            migrationBuilder.DropColumn(
                name: "TargetWarehouseId",
                schema: "warehouse",
                table: "purchase_orders");

            migrationBuilder.DropColumn(
                name: "AcceptedServiceQty",
                schema: "warehouse",
                table: "purchase_order_items");

            migrationBuilder.DropColumn(
                name: "ServiceAcceptanceNote",
                schema: "warehouse",
                table: "purchase_order_items");

            migrationBuilder.DropColumn(
                name: "ServiceAcceptedAt",
                schema: "warehouse",
                table: "purchase_order_items");

            migrationBuilder.DropColumn(
                name: "ServiceAcceptedByName",
                schema: "warehouse",
                table: "purchase_order_items");

            migrationBuilder.AlterColumn<string>(
                name: "ProjectCode",
                schema: "warehouse",
                table: "purchase_plans",
                type: "character varying(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "character varying(50)",
                oldMaxLength: 50,
                oldNullable: true);
        }
    }
}
