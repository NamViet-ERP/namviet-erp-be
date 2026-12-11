using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Tests.Warehouse;

public class MaterialsExportExcelTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly MaterialsController _controller;

    private const string ExpectedContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public MaterialsExportExcelTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new WarehouseDbContext(options);

        _db.MaterialCategories.AddRange(
            new MaterialCategory { Id = 1, Code = "CAT1", Name = "Kim khí & Thép", Level = 1, ParentId = null, IsActive = true },
            new MaterialCategory { Id = 2, Code = "CAT2", Name = "Thép hình", Level = 2, ParentId = 1, IsActive = true },
            new MaterialCategory { Id = 3, Code = "CAT3", Name = "Thép chữ I", Level = 3, ParentId = 2, IsActive = true },
            new MaterialCategory { Id = 4, Code = "CAT4", Name = "Cán nóng", Level = 4, ParentId = 3, IsActive = true },
            new MaterialCategory { Id = 5, Code = "CAT5", Name = "I150", Level = 5, ParentId = 4, IsActive = true },
            new MaterialCategory { Id = 10, Code = "ONG1", Name = "Ống & Phụ kiện", Level = 1, ParentId = null, IsActive = true },
            new MaterialCategory { Id = 11, Code = "ONG2", Name = "Ống nhựa PVC", Level = 2, ParentId = 10, IsActive = true });

        _db.Materials.AddRange(
            new Material
            {
                MaterialCode = "TH-I150-HP",
                MaterialName = "Thép hình I150 Hòa Phát",
                CategoryId = 5,
                Unit = "Cây",
                TechnicalSpec = "I150x75x5x7x6000mm",
                Origin = "Hòa Phát • Việt Nam (ĐNA)",
                GeneralTechnicalSpec = "Thép kết cấu SS400",
                QualityStandard = "TCVN 7571-16",
                CeilingPrice = 2450000m,
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "ONG-PVC-D90",
                MaterialName = "Ống nhựa PVC D90",
                CategoryId = 11,
                Unit = "Cây",
                TechnicalSpec = "D90x3.0x4000mm",
                Origin = "Nhật Bản (G7)",
                CeilingPrice = 95000m,
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "TH-OLD-01",
                MaterialName = "Thép tấm ngừng dùng",
                CategoryId = 2,
                Unit = "Tấm",
                Origin = "SeAH • Hàn Quốc",
                IsActive = false,
            },
            new Material
            {
                MaterialCode = "DEL-01",
                MaterialName = "Vật tư đã xóa mềm",
                CategoryId = 2,
                Unit = "Cái",
                IsActive = false,
                DeletedAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            });

        _db.SaveChanges();

        var excelService = new MaterialImportExcelService(_db);
        _controller = new MaterialsController(_db, excelService);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task ExportExcel_DefaultFilter_ReturnsValidXlsxWithActiveMaterialsAndExpectedColumns()
    {
        var result = await _controller.ExportExcel(ct: CancellationToken.None);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal(ExpectedContentType, file.ContentType);
        Assert.StartsWith("danh-muc-vat-tu-", file.FileDownloadName);
        Assert.EndsWith(".xlsx", file.FileDownloadName);

        using var ms = new MemoryStream(file.FileContents);
        using var workbook = new XLWorkbook(ms);
        var sheet = workbook.Worksheets.First();

        var expectedHeaders = new[]
        {
            "STT",
            "Mã vật tư",
            "Tên vật tư",
            "Đơn vị tính",
            "Danh mục (Cấp 1)",
            "Nhóm vật tư (Cấp 2)",
            "Loại vật tư (Cấp 3)",
            "Phân loại (Cấp 4)",
            "Kiểu (Cấp 5)",
            "Quy cách / Thông số chính",
            "Hãng",
            "Xuất xứ",
            "Thông số kỹ thuật chung",
            "Tiêu chuẩn chất lượng",
            "Giá trần (VNĐ)",
            "Trạng thái",
        };

        for (var col = 0; col < expectedHeaders.Length; col++)
        {
            var headerCell = sheet.Cell(1, col + 1);
            Assert.Equal(expectedHeaders[col], headerCell.GetString());
            Assert.True(headerCell.Style.Font.Bold);
            Assert.Equal(XLColor.FromHtml("#1F4E79").Color, headerCell.Style.Fill.BackgroundColor.Color);
        }

        // Default filter excludes inactive & soft-deleted -> 2 rows (sorted by MaterialCode: ONG-PVC-D90, TH-I150-HP)
        Assert.Equal(3, sheet.LastRowUsed()!.RowNumber());

        // Row 2: ONG-PVC-D90
        Assert.Equal(1, sheet.Cell(2, 1).GetValue<int>());
        Assert.Equal("ONG-PVC-D90", sheet.Cell(2, 2).GetString());
        Assert.Equal("Ống nhựa PVC D90", sheet.Cell(2, 3).GetString());
        Assert.Equal("Cây", sheet.Cell(2, 4).GetString());
        Assert.Equal("Ống & Phụ kiện", sheet.Cell(2, 5).GetString());
        Assert.Equal("Ống nhựa PVC", sheet.Cell(2, 6).GetString());
        Assert.Equal(string.Empty, sheet.Cell(2, 11).GetString());
        Assert.Equal("Nhật Bản (G7)", sheet.Cell(2, 12).GetString());
        Assert.Equal(95000m, sheet.Cell(2, 15).GetValue<decimal>());
        Assert.Equal("Đang dùng", sheet.Cell(2, 16).GetString());

        // Row 3: TH-I150-HP (all 5 levels + Brand & Origin)
        Assert.Equal(2, sheet.Cell(3, 1).GetValue<int>());
        Assert.Equal("TH-I150-HP", sheet.Cell(3, 2).GetString());
        Assert.Equal("Kim khí & Thép", sheet.Cell(3, 5).GetString());
        Assert.Equal("Thép hình", sheet.Cell(3, 6).GetString());
        Assert.Equal("Thép chữ I", sheet.Cell(3, 7).GetString());
        Assert.Equal("Cán nóng", sheet.Cell(3, 8).GetString());
        Assert.Equal("I150", sheet.Cell(3, 9).GetString());
        Assert.Equal("I150x75x5x7x6000mm", sheet.Cell(3, 10).GetString());
        Assert.Equal("Hòa Phát", sheet.Cell(3, 11).GetString());
        Assert.Equal("Việt Nam (ĐNA)", sheet.Cell(3, 12).GetString());
        Assert.Equal("Thép kết cấu SS400", sheet.Cell(3, 13).GetString());
        Assert.Equal("TCVN 7571-16", sheet.Cell(3, 14).GetString());
        Assert.Equal(2450000m, sheet.Cell(3, 15).GetValue<decimal>());
        Assert.Equal("#,##0", sheet.Cell(3, 15).Style.NumberFormat.Format);
        Assert.Equal("Đang dùng", sheet.Cell(3, 16).GetString());
    }

    [Fact]
    public async Task ExportExcel_FilterByStatusSearchAndCategoryId_FiltersCorrectly()
    {
        // 1. status = "inactive"
        var inactiveResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(status: "inactive", ct: CancellationToken.None));
        using (var ms = new MemoryStream(inactiveResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("TH-OLD-01", sheet.Cell(2, 2).GetString());
            Assert.Equal("SeAH", sheet.Cell(2, 11).GetString());
            Assert.Equal("Hàn Quốc", sheet.Cell(2, 12).GetString());
            Assert.Equal("Ngừng sử dụng", sheet.Cell(2, 16).GetString());
        }

        // 2. search = "hoa phat" (Vietnamese unaccented)
        var searchResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(search: "hoa phat", ct: CancellationToken.None));
        using (var ms = new MemoryStream(searchResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("TH-I150-HP", sheet.Cell(2, 2).GetString());
        }

        // 3. categoryId = 1 (subtree under Kim khí & Thép) + status = "all"
        var catResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(categoryId: 1, status: "all", ct: CancellationToken.None));
        using (var ms = new MemoryStream(catResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(3, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("TH-I150-HP", sheet.Cell(2, 2).GetString());
            Assert.Equal("TH-OLD-01", sheet.Cell(3, 2).GetString());
        }

        // 4. Invalid status -> BadRequest
        var badResult = await _controller.ExportExcel(status: "bogus", ct: CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badResult);
    }

    [Fact]
    public async Task ExportExcel_WhenPathFilterMatchesNothing_ReturnsEmptyWorkbookWithHeaders()
    {
        var result = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(danhMuc: "Danh mục không tồn tại", ct: CancellationToken.None));

        using var ms = new MemoryStream(result.FileContents);
        using var wb = new XLWorkbook(ms);
        var sheet = wb.Worksheets.First();

        Assert.Equal(1, sheet.LastRowUsed()!.RowNumber());
        Assert.Equal("STT", sheet.Cell(1, 1).GetString());
    }
}
