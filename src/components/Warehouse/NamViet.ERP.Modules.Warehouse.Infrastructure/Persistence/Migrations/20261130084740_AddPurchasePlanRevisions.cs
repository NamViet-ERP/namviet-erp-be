using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchasePlanRevisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsLatestRevision",
                schema: "warehouse",
                table: "purchase_plans",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "RevisionNumber",
                schema: "warehouse",
                table: "purchase_plans",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "RootPlanCode",
                schema: "warehouse",
                table: "purchase_plans",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SupersededByPlanCode",
                schema: "warehouse",
                table: "purchase_plans",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SupersedesPlanCode",
                schema: "warehouse",
                table: "purchase_plans",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SourcePlanLineId",
                schema: "warehouse",
                table: "purchase_plan_lines",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_purchase_plans_RootPlanCode_IsLatestRevision",
                schema: "warehouse",
                table: "purchase_plans",
                columns: new[] { "RootPlanCode", "IsLatestRevision" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_purchase_plans_RootPlanCode_IsLatestRevision",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "IsLatestRevision",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "RevisionNumber",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "RootPlanCode",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "SupersededByPlanCode",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "SupersedesPlanCode",
                schema: "warehouse",
                table: "purchase_plans");

            migrationBuilder.DropColumn(
                name: "SourcePlanLineId",
                schema: "warehouse",
                table: "purchase_plan_lines");
        }
    }
}
