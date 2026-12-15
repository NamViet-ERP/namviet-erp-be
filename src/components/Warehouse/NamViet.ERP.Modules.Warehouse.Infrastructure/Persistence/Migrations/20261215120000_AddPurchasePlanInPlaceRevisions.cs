using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations;

public partial class AddPurchasePlanInPlaceRevisions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "CurrentRevisionNumber",
            schema: "warehouse",
            table: "purchase_plans",
            type: "integer",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.CreateTable(
            name: "purchase_plan_revisions",
            schema: "warehouse",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                PlanCode = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                RevisionNumber = table.Column<int>(type: "integer", nullable: false),
                Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false, defaultValue: "draft"),
                Reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                BudgetTotal = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                PreviousBudgetTotal = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                LinesJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "[]"),
                CreatedById = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                SubmittedById = table.Column<Guid>(type: "uuid", nullable: true),
                SubmittedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                SubmittedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                L1ApprovedById = table.Column<Guid>(type: "uuid", nullable: true),
                L1ApprovedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                L1ApprovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                L2ApprovedById = table.Column<Guid>(type: "uuid", nullable: true),
                L2ApprovedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                L2ApprovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RejectedById = table.Column<Guid>(type: "uuid", nullable: true),
                RejectedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                RejectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RejectReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_purchase_plan_revisions", x => x.Id);
                table.ForeignKey(
                    name: "FK_purchase_plan_revisions_purchase_plans_PlanCode",
                    column: x => x.PlanCode,
                    principalSchema: "warehouse",
                    principalTable: "purchase_plans",
                    principalColumn: "Code",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_purchase_plan_revisions_PlanCode",
            schema: "warehouse",
            table: "purchase_plan_revisions",
            column: "PlanCode");

        migrationBuilder.CreateIndex(
            name: "IX_purchase_plan_revisions_PlanCode_RevisionNumber",
            schema: "warehouse",
            table: "purchase_plan_revisions",
            columns: new[] { "PlanCode", "RevisionNumber" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_purchase_plan_revisions_Status",
            schema: "warehouse",
            table: "purchase_plan_revisions",
            column: "Status");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "purchase_plan_revisions",
            schema: "warehouse");

        migrationBuilder.DropColumn(
            name: "CurrentRevisionNumber",
            schema: "warehouse",
            table: "purchase_plans");
    }
}
