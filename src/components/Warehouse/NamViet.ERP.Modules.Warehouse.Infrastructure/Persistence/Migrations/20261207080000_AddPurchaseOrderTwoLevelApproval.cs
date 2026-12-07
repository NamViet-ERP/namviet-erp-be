using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations;

[DbContext(typeof(WarehouseDbContext))]
[Migration("20261207080000_AddPurchaseOrderTwoLevelApproval")]
public class AddPurchaseOrderTwoLevelApproval : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "SubmittedById",
            schema: "warehouse",
            table: "purchase_orders",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SubmittedByName",
            schema: "warehouse",
            table: "purchase_orders",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "SubmittedAt",
            schema: "warehouse",
            table: "purchase_orders",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "L1ApprovedById",
            schema: "warehouse",
            table: "purchase_orders",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "L1ApprovedByName",
            schema: "warehouse",
            table: "purchase_orders",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "L1ApprovedAt",
            schema: "warehouse",
            table: "purchase_orders",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "L2ApprovedById",
            schema: "warehouse",
            table: "purchase_orders",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "L2ApprovedByName",
            schema: "warehouse",
            table: "purchase_orders",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "L2ApprovedAt",
            schema: "warehouse",
            table: "purchase_orders",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "RejectedById",
            schema: "warehouse",
            table: "purchase_orders",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RejectedByName",
            schema: "warehouse",
            table: "purchase_orders",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "RejectedAt",
            schema: "warehouse",
            table: "purchase_orders",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RejectReason",
            schema: "warehouse",
            table: "purchase_orders",
            type: "character varying(1000)",
            maxLength: 1000,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_purchase_orders_ApprovalStatus",
            schema: "warehouse",
            table: "purchase_orders",
            column: "ApprovalStatus");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_purchase_orders_ApprovalStatus",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "SubmittedById",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "SubmittedByName",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "SubmittedAt",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "L1ApprovedById",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "L1ApprovedByName",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "L1ApprovedAt",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "L2ApprovedById",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "L2ApprovedByName",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "L2ApprovedAt",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "RejectedById",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "RejectedByName",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "RejectedAt",
            schema: "warehouse",
            table: "purchase_orders");

        migrationBuilder.DropColumn(
            name: "RejectReason",
            schema: "warehouse",
            table: "purchase_orders");
    }
}
