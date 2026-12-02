using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPurchasePaymentDocTypes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "purchasing_payment_doc_types",
                schema: "warehouse",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    SortOrder = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    IsSystem = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_purchasing_payment_doc_types", x => x.Id);
                });

            migrationBuilder.InsertData(
                schema: "warehouse",
                table: "purchasing_payment_doc_types",
                columns: new[] { "Id", "Code", "CreatedAt", "Description", "IsActive", "IsSystem", "Name", "SortOrder", "UpdatedAt" },
                values: new object[,]
                {
                    { 1, "CO", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Giấy chứng nhận xuất xứ (Certificate of Origin)", true, true, "C/O", 1, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 2, "CQ", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Giấy chứng nhận chất lượng (Certificate of Quality)", true, true, "C/Q", 2, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 3, "DNTT", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Phiếu đề nghị thanh toán", true, true, "Đề nghị thanh toán", 3, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 4, "CONTRACT", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Hợp đồng mua bán / nguyên tắc", true, true, "Hợp đồng", 4, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 5, "INVOICE", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Hóa đơn tài chính / VAT", true, true, "Hóa đơn", 5, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 6, "BBNT", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Biên bản nghiệm thu hoàn thành / chất lượng", true, true, "Biên bản nghiệm thu", 6, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 7, "BBGH", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Biên bản giao nhận hàng hóa", true, true, "Biên bản giao hàng", 7, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 8, "OTHER", new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "Chứng từ khác", true, true, "Khác", 8, new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) }
                });

            migrationBuilder.CreateIndex(
                name: "IX_purchasing_payment_doc_types_Code",
                schema: "warehouse",
                table: "purchasing_payment_doc_types",
                column: "Code",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "purchasing_payment_doc_types",
                schema: "warehouse");
        }
    }
}
