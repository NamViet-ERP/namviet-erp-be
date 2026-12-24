using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Tests.Wms;

public class ExportExcelServiceTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ExportExcelService _service;

    public ExportExcelServiceTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"export-excel-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _service = new ExportExcelService(_db);

        SeedMaterial("ONG-HDPE-D110", "Ống nhựa HDPE Ø110 PN10", "Cây", ceilingPrice: 250_000m);
        SeedMaterial("CO-90-D60", "Co 90° uPVC D60", "Cái", ceilingPrice: 45_000m);
        SeedMaterial("CAP-CVV-1", "Cáp điện Cadivi CVV 3x10", "Mét", ceilingPrice: 120_000m);
        SeedMaterial("CAP-CVV-2", "Cáp điện Cadivi CVV 3x10", "Mét", ceilingPrice: 130_000m);
        SeedMaterial("VT-INACTIVE", "Van bướm tay gạt DN100", "Cái", isActive: false);
        SeedMaterial("VT-DELETED", "Mặt bích thép DN100", "Cái", deletedAt: DateTime.UtcNow.AddDays(-1));
    }

    [Fact]
    public void GenerateTemplate_returns_xlsx_with_expected_sheet_and_headers_without_price()
    {
        var bytes = _service.GenerateTemplate();
        Assert.NotEmpty(bytes);

        using var ms = new MemoryStream(bytes);
        using var workbook = new XLWorkbook(ms);
        var sheet = workbook.Worksheet("Phieu xuat");
        Assert.Equal("Mã vật tư", sheet.Cell(1, 1).GetString());
        Assert.Equal("Tên vật tư", sheet.Cell(1, 2).GetString());
        Assert.Equal("Đơn vị tính", sheet.Cell(1, 3).GetString());
        Assert.Equal("Số lượng", sheet.Cell(1, 4).GetString());
        Assert.True(string.IsNullOrWhiteSpace(sheet.Cell(1, 5).GetString()));
    }

    [Fact]
    public async Task ParseImportFileAsync_matches_by_code_and_returns_no_price_fields()
    {
        var bytes = BuildWorkbookBytes(
            rowOffset: 0,
            headers: ["Mã vật tư", "Tên vật tư", "Đơn vị tính", "Số lượng"],
            rows: [
                (["ong-hdpe-d110", "", "", "12"], false),
            ]);

        await using var stream = new MemoryStream(bytes);
        var result = await _service.ParseImportFileAsync(stream, "phieu-xuat.xlsx");

        Assert.Equal(1, result.TotalRows);
        Assert.Equal(1, result.ValidRows);
        Assert.Empty(result.Errors);
        var line = Assert.Single(result.Lines);
        Assert.Equal("ONG-HDPE-D110", line.MaterialCode);
        Assert.Equal("Ống nhựa HDPE Ø110 PN10", line.MaterialName);
        Assert.Equal("Cây", line.Unit);
        Assert.Equal(12m, line.Qty);
        Assert.Equal([2], line.RowNumbers);

        var propNames = typeof(ExportParsedLineDto).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain(propNames, p => p.Contains("Price", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ParseImportFileAsync_matches_by_name_with_phi_degree_and_extra_spaces()
    {
        var bytes = BuildWorkbookBytes(
            rowOffset: 0,
            headers: ["Mã VT", "Mã tên mới", "SL"],
            rows: [
                (["", "  Ong   nhua HDPE   Ф110   PN10 ", "5"], false),
                (["", "Co 90⁰ uPVC D60", "8"], false),
            ]);

        await using var stream = new MemoryStream(bytes);
        var result = await _service.ParseImportFileAsync(stream, "xuat-theo-ten.xlsx");

        Assert.Equal(2, result.TotalRows);
        Assert.Equal(2, result.ValidRows);
        Assert.Empty(result.Errors);
        Assert.Equal("ONG-HDPE-D110", result.Lines[0].MaterialCode);
        Assert.Equal("CO-90-D60", result.Lines[1].MaterialCode);
    }

    [Fact]
    public async Task ParseImportFileAsync_skips_hidden_rows_and_detects_header_on_row_3()
    {
        var bytes = BuildWorkbookBytes(
            rowOffset: 2,
            headers: ["Mã hàng", "Tên hàng", "S.LG"],
            rows: [
                (["ONG-HDPE-D110", "", "3"], false),
                (["CO-90-D60", "", "99"], true),
                (["ONG-HDPE-D110", "", "7"], false),
            ]);

        await using var stream = new MemoryStream(bytes);
        var result = await _service.ParseImportFileAsync(stream, "filtered.xlsx");

        Assert.Equal(2, result.TotalRows);
        Assert.Equal(1, result.ValidRows);
        Assert.Empty(result.Errors);
        var line = Assert.Single(result.Lines);
        Assert.Equal("ONG-HDPE-D110", line.MaterialCode);
        Assert.Equal(10m, line.Qty);
        Assert.Equal([4, 6], line.RowNumbers);
    }

    [Fact]
    public async Task ParseImportFileAsync_reports_ambiguous_name_unknown_inactive_deleted_and_invalid_qty()
    {
        var bytes = BuildWorkbookBytes(
            rowOffset: 0,
            headers: ["Mã vật tư", "Tên vật tư", "SLG"],
            rows: [
                (["", "Cáp điện Cadivi CVV 3x10", "4"], false),
                (["", "Vật tư không tồn tại", "2"], false),
                (["VT-INACTIVE", "", "2"], false),
                (["VT-DELETED", "", "2"], false),
                (["CO-90-D60", "", "0"], false),
                (["CO-90-D60", "", "-3"], false),
            ]);

        await using var stream = new MemoryStream(bytes);
        var result = await _service.ParseImportFileAsync(stream, "errors.xlsx");

        Assert.Equal(6, result.TotalRows);
        Assert.Equal(0, result.ValidRows);
        Assert.Empty(result.Lines);
        Assert.Equal(6, result.Errors.Count);

        Assert.Equal(2, result.Errors[0].Row);
        Assert.Contains("trùng nhiều mã", result.Errors[0].Message);

        Assert.Equal(3, result.Errors[1].Row);
        Assert.Contains("Không tìm thấy vật tư", result.Errors[1].Message);

        Assert.Equal(4, result.Errors[2].Row);
        Assert.Contains("ngừng sử dụng", result.Errors[2].Message);

        Assert.Equal(5, result.Errors[3].Row);
        Assert.Contains("đã bị xóa", result.Errors[3].Message);

        Assert.Equal(6, result.Errors[4].Row);
        Assert.Equal("qty", result.Errors[4].Field);

        Assert.Equal(7, result.Errors[5].Row);
        Assert.Equal("qty", result.Errors[5].Field);
    }

    [Fact]
    public async Task ParseImportFileAsync_throws_DomainRuleException_when_required_columns_missing()
    {
        var bytes = BuildWorkbookBytes(
            rowOffset: 0,
            headers: ["Đơn vị tính", "Ghi chú"],
            rows: [
                (["Cái", "Không có mã, tên hay số lượng"], false),
            ]);

        await using var stream = new MemoryStream(bytes);
        await Assert.ThrowsAsync<DomainRuleException>(
            () => _service.ParseImportFileAsync(stream, "missing-cols.xlsx"));
    }

    [Fact]
    public void ExportsController_import_endpoints_have_RequireAnyPermission_for_create_and_update()
    {
        var expectedPolicy = PermissionPolicies.AnyName("wms.exports.create", "wms.exports.update");

        var templateMethod = typeof(ExportsController).GetMethod(nameof(ExportsController.DownloadImportTemplate));
        Assert.NotNull(templateMethod);
        var templateAttr = Assert.Single(templateMethod!
            .GetCustomAttributes(typeof(RequireAnyPermissionAttribute), false)
            .Cast<RequireAnyPermissionAttribute>());
        Assert.Equal(expectedPolicy, templateAttr.Policy);

        var parseMethod = typeof(ExportsController).GetMethod(nameof(ExportsController.ParseImportFile));
        Assert.NotNull(parseMethod);
        var parseAttr = Assert.Single(parseMethod!
            .GetCustomAttributes(typeof(RequireAnyPermissionAttribute), false)
            .Cast<RequireAnyPermissionAttribute>());
        Assert.Equal(expectedPolicy, parseAttr.Policy);
    }

    [Fact]
    public async Task ParseImportFileAsync_skips_hidden_first_sheets_and_reads_first_visible_sheet()
    {
        using var workbook = new XLWorkbook();
        var hiddenSheet = workbook.Worksheets.Add("Du toan");
        hiddenSheet.Cell(1, 1).Value = "Ghi chú";
        hiddenSheet.Visibility = XLWorksheetVisibility.Hidden;

        var veryHiddenSheet = workbook.Worksheets.Add("Kiem ke");
        veryHiddenSheet.Cell(1, 1).Value = "Ghi chú";
        veryHiddenSheet.Visibility = XLWorksheetVisibility.VeryHidden;

        var visibleSheet = workbook.Worksheets.Add("Xuat kho");
        visibleSheet.Cell(3, 1).Value = "Mã vật tư";
        visibleSheet.Cell(3, 2).Value = "Số lượng";
        visibleSheet.Cell(4, 1).Value = "ONG-HDPE-D110";
        visibleSheet.Cell(4, 2).Value = 15;

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        ms.Position = 0;

        var result = await _service.ParseImportFileAsync(ms, "multi-sheet.xlsx");

        Assert.Equal(1, result.TotalRows);
        Assert.Equal(1, result.ValidRows);
        Assert.Empty(result.Errors);
        var line = Assert.Single(result.Lines);
        Assert.Equal("ONG-HDPE-D110", line.MaterialCode);
        Assert.Equal(15m, line.Qty);
        Assert.Equal([4], line.RowNumbers);
    }

    [Fact]
    public async Task ParseImportFileAsync_allows_3mb_file_and_rejects_over_10mb()
    {
        var bytes = BuildWorkbookBytes(
            rowOffset: 0,
            headers: ["Mã vật tư", "Số lượng"],
            rows: [
                (["ONG-HDPE-D110", "5"], false),
            ]);

        await using var stream3Mb = new ReportedLengthStream(new MemoryStream(bytes), 3_200_000L);
        var result = await _service.ParseImportFileAsync(stream3Mb, "large-3mb.xlsx");
        Assert.Equal(1, result.ValidRows);

        await using var stream11Mb = new ReportedLengthStream(new MemoryStream(bytes), 11L * 1024 * 1024);
        var ex = await Assert.ThrowsAsync<DomainRuleException>(
            () => _service.ParseImportFileAsync(stream11Mb, "too-large.xlsx"));
        Assert.Contains("10MB", ex.Message);
    }

    [Fact]
    public async Task ParseImportFileAsync_resolves_reducer_dn_parenthesized_phi_alias()
    {
        SeedMaterial(
            "PK-GIAM-GTĐ-ĐT-PN16-DN125/65",
            "Giảm-Giảm thép đúc-Đồng tâm-PN16-DN125/65 (Ø140/Ø76)",
            "Cái");

        var bytes = BuildWorkbookBytes(
            rowOffset: 0,
            headers: ["Tên vật tư", "Số lượng"],
            rows: [
                (["Giảm-Giảm thép đúc-Đồng tâm-PN16-Ø140/Ø76", "4"], false),
            ]);

        await using var stream = new MemoryStream(bytes);
        var result = await _service.ParseImportFileAsync(stream, "reducer-alias.xlsx");

        Assert.Equal(1, result.TotalRows);
        Assert.Equal(1, result.ValidRows);
        Assert.Empty(result.Errors);
        var line = Assert.Single(result.Lines);
        Assert.Equal("PK-GIAM-GTĐ-ĐT-PN16-DN125/65", line.MaterialCode);
        Assert.Equal("Giảm-Giảm thép đúc-Đồng tâm-PN16-DN125/65 (Ø140/Ø76)", line.MaterialName);
        Assert.Equal(4m, line.Qty);
    }

    private sealed class ReportedLengthStream(Stream inner, long reportedLength) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => reportedLength;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private void SeedMaterial(
        string code,
        string name,
        string unit,
        decimal? ceilingPrice = null,
        bool isActive = true,
        DateTime? deletedAt = null)
    {
        _db.Materials.Add(new Material
        {
            MaterialCode = code,
            MaterialName = name,
            CategoryId = 1,
            Unit = unit,
            CeilingPrice = ceilingPrice,
            IsActive = isActive,
            DeletedAt = deletedAt,
        });
        _db.SaveChanges();
    }

    private static byte[] BuildWorkbookBytes(
        int rowOffset,
        string[] headers,
        (string[] Cells, bool IsHidden)[] rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Sheet1");

        var headerRowNumber = 1 + rowOffset;
        for (var c = 0; c < headers.Length; c++)
            sheet.Cell(headerRowNumber, c + 1).Value = headers[c];

        for (var r = 0; r < rows.Length; r++)
        {
            var excelRowNumber = headerRowNumber + 1 + r;
            var (cells, isHidden) = rows[r];
            for (var c = 0; c < cells.Length; c++)
                sheet.Cell(excelRowNumber, c + 1).Value = cells[c];
            if (isHidden)
                sheet.Row(excelRowNumber).Hide();
        }

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }
}
