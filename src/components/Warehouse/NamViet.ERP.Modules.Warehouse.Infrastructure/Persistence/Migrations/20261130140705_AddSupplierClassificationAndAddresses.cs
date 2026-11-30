using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSupplierClassificationAndAddresses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AttachmentNote",
                schema: "warehouse",
                table: "suppliers",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Classification",
                schema: "warehouse",
                table: "suppliers",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FactoryAddress",
                schema: "warehouse",
                table: "suppliers",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeadquartersAddress",
                schema: "warehouse",
                table: "suppliers",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AttachmentNote",
                schema: "warehouse",
                table: "suppliers");

            migrationBuilder.DropColumn(
                name: "Classification",
                schema: "warehouse",
                table: "suppliers");

            migrationBuilder.DropColumn(
                name: "FactoryAddress",
                schema: "warehouse",
                table: "suppliers");

            migrationBuilder.DropColumn(
                name: "HeadquartersAddress",
                schema: "warehouse",
                table: "suppliers");
        }
    }
}
