using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using System.Text;
using Xunit;

namespace NamViet.ERP.Tests.Purchasing;

public class ServiceExpenseImportExcelServiceTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ServiceExpenseImportExcelService _service;
    private readonly ServiceExpenseItemsController _controller;

    public ServiceExpenseImportExcelServiceTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"service-import-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        _db = new WarehouseDbContext(options);
        _service = new ServiceExpenseImportExcelService(_db);
        _controller = new ServiceExpenseItemsController(_db, _service);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    #region Template Generation Tests

    [Fact]
    public async Task GenerateTemplateAsync_GeneratesValidExcelWithHeadersAndSampleRows()
    {
        var bytes = await _service.GenerateTemplateAsync(CancellationToken.None);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        using var ms = new MemoryStream(bytes);
        using var workbook = new XLWorkbook(ms);

        var sheet = workbook.Worksheet("Dich vu & Chi phi");
        Assert.NotNull(sheet);

        // Verify headers
        Assert.Equal("Mã (*)", sheet.Cell(1, 1).GetString());
        Assert.Equal("Tên dịch vụ / chi phí (*)", sheet.Cell(1, 2).GetString());
        Assert.Equal("Phân loại (*) [Dịch vụ / Chi phí ngoài]", sheet.Cell(1, 3).GetString());
        Assert.Equal("Đơn vị tính (*)", sheet.Cell(1, 4).GetString());
        Assert.Equal("Đơn giá tham chiếu", sheet.Cell(1, 5).GetString());
        Assert.Equal("Ghi chú", sheet.Cell(1, 6).GetString());

        // Verify sample row 1
        Assert.Equal("DV-VC-01", sheet.Cell(2, 1).GetString());
        Assert.Equal("Vận chuyển thiết bị công trình", sheet.Cell(2, 2).GetString());
        Assert.Equal("Dịch vụ", sheet.Cell(2, 3).GetString());
        Assert.Equal("Chuyến", sheet.Cell(2, 4).GetString());
        Assert.Equal(15000000m, sheet.Cell(2, 5).GetValue<decimal>());
        Assert.Equal("Vận chuyển nội thành và liên tỉnh", sheet.Cell(2, 6).GetString());

        // Verify sample row 2
        Assert.Equal("CP-TK-01", sheet.Cell(3, 1).GetString());
        Assert.Equal("Chi phí tiếp khách và điều hành dự án", sheet.Cell(3, 2).GetString());
        Assert.Equal("Chi phí ngoài", sheet.Cell(3, 3).GetString());
        Assert.Equal("Gói", sheet.Cell(3, 4).GetString());
        Assert.Equal(5000000m, sheet.Cell(3, 5).GetValue<decimal>());
        Assert.Equal("Phê duyệt theo định mức dự toán", sheet.Cell(3, 6).GetString());

        // Verify guide sheet
        var guideSheet = workbook.Worksheet("Huong dan");
        Assert.NotNull(guideSheet);
        Assert.Contains("HƯỚNG DẪN", guideSheet.Cell(1, 1).GetString());
    }

    #endregion

    #region Parse Import File Tests

    [Fact]
    public async Task ParseImportFileAsync_ValidExcelFile_ReturnsCorrectParsedRows()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("DV-BOC-XEP", "Bốc xếp hàng hóa tại cảng", "Dịch vụ", "Tấn", "250000", "Bốc xếp vật tư nặng"),
            ("CP-LE-PHI", "Lệ phí hải quan kiểm định", "Chi phí ngoài", "Lô", "1200000", "Lệ phí nhà nước"),
        });

        var result = await _service.ParseImportFileAsync(ms, "dich_vu.xlsx", CancellationToken.None);

        Assert.Equal(2, result.TotalRows);
        Assert.Equal(2, result.ValidRows);
        Assert.Equal(0, result.ErrorRows);
        Assert.Equal(0, result.ExistingRows);

        var row1 = result.Rows[0];
        Assert.Equal("DV-BOC-XEP", row1.Code);
        Assert.Equal("Bốc xếp hàng hóa tại cảng", row1.Name);
        Assert.Equal("service", row1.Type);
        Assert.Equal("Tấn", row1.Unit);
        Assert.Equal(250000m, row1.ReferencePrice);
        Assert.True(row1.IsValid);
        Assert.Null(row1.ErrorMessage);
        Assert.False(row1.IsExisting);

        var row2 = result.Rows[1];
        Assert.Equal("CP-LE-PHI", row2.Code);
        Assert.Equal("Lệ phí hải quan kiểm định", row2.Name);
        Assert.Equal("expense", row2.Type);
        Assert.Equal("Lô", row2.Unit);
        Assert.Equal(1200000m, row2.ReferencePrice);
        Assert.True(row2.IsValid);
    }

    [Fact]
    public async Task ParseImportFileAsync_ValidCsvFile_ParsesCorrectly()
    {
        var csvContent =
            "Mã,Tên dịch vụ / chi phí,Phân loại,Đơn vị tính,Đơn giá tham chiếu,Ghi chú\n" +
            "DV-KHAO-SAT,Khảo sát địa hình mặt bằng,Dịch vụ,Gói,20000000,Khảo sát trước thi công\n" +
            "CP-CONG-TAC,Chi phí công tác kỹ sư dự án,Chi phí ngoài,Người/Ngày,1500000,Theo định mức";

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csvContent));
        var result = await _service.ParseImportFileAsync(ms, "data.csv", CancellationToken.None);

        Assert.Equal(2, result.TotalRows);
        Assert.Equal(2, result.ValidRows);
        Assert.Equal(0, result.ErrorRows);

        Assert.Equal("DV-KHAO-SAT", result.Rows[0].Code);
        Assert.Equal("service", result.Rows[0].Type);
        Assert.Equal("CP-CONG-TAC", result.Rows[1].Code);
        Assert.Equal("expense", result.Rows[1].Type);
    }

    [Fact]
    public async Task ParseImportFileAsync_IdentifiesExistingItemsInDb()
    {
        _db.ServiceExpenseItems.Add(new ServiceExpenseItem
        {
            Code = "DV-EXISTING",
            Name = "Dịch vụ đã có trong DB",
            Type = "service",
            Unit = "Lần",
            IsActive = true
        });
        await _db.SaveChangesAsync();

        using var ms = CreateTestExcelStream(new[]
        {
            ("DV-EXISTING", "Dịch vụ đã có", "Dịch vụ", "Lần", "1000000", "Đã có"),
            ("DV-NEW-ITEM", "Dịch vụ mới tinh", "Dịch vụ", "Hệ", "5000000", "Mới tinh"),
        });

        var result = await _service.ParseImportFileAsync(ms, "test.xlsx", CancellationToken.None);

        Assert.Equal(2, result.TotalRows);
        Assert.Equal(1, result.ExistingRows);

        Assert.True(result.Rows[0].IsExisting);
        Assert.False(result.Rows[1].IsExisting);
    }

    [Fact]
    public async Task ParseImportFileAsync_DuplicateCodeInFile_FlagsDuplicateError()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("DV-TRUNG", "Lần xuất hiện 1", "Dịch vụ", "Chuyến", "100000", ""),
            ("DV-TRUNG", "Lần xuất hiện 2 trùng mã", "Dịch vụ", "Chuyến", "200000", ""),
        });

        var result = await _service.ParseImportFileAsync(ms, "test.xlsx", CancellationToken.None);

        Assert.Equal(2, result.TotalRows);
        Assert.Equal(1, result.ValidRows);
        Assert.Equal(1, result.ErrorRows);

        Assert.True(result.Rows[0].IsValid);
        Assert.False(result.Rows[1].IsValid);
        Assert.Contains("trùng lặp", result.Rows[1].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ParseImportFileAsync_MissingRequiredFields_FlagsValidationErrors()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("", "Không có mã", "Dịch vụ", "Gói", "1000", ""),
            ("DV-NO-NAME", "", "Dịch vụ", "Gói", "1000", ""),
            ("DV-NO-UNIT", "Có tên nhưng không có đơn vị tính", "Dịch vụ", "", "1000", ""),
        });

        var result = await _service.ParseImportFileAsync(ms, "test.xlsx", CancellationToken.None);

        Assert.Equal(3, result.TotalRows);
        Assert.Equal(0, result.ValidRows);
        Assert.Equal(3, result.ErrorRows);

        Assert.Contains("Mã không được để trống", result.Rows[0].ErrorMessage);
        Assert.Contains("Tên dịch vụ / chi phí không được để trống", result.Rows[1].ErrorMessage);
        Assert.Contains("Đơn vị tính không được để trống", result.Rows[2].ErrorMessage);
    }

    [Fact]
    public async Task ParseImportFileAsync_InvalidCodeFormat_FlagsError()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("DV CO DAU CACH", "Mã có dấu cách", "Dịch vụ", "Gói", "1000", ""),
            ("DV@#$!", "Mã có ký tự lạ", "Dịch vụ", "Gói", "1000", ""),
        });

        var result = await _service.ParseImportFileAsync(ms, "test.xlsx", CancellationToken.None);

        Assert.Equal(2, result.TotalRows);
        Assert.Equal(0, result.ValidRows);
        Assert.False(result.Rows[0].IsValid);
        Assert.False(result.Rows[1].IsValid);
        Assert.Contains("ký tự đặc biệt", result.Rows[0].ErrorMessage);
    }

    [Fact]
    public async Task ParseImportFileAsync_VariousTypeFormats_NormalizedCorrectly()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("T1", "Item 1", "DỊCH VỤ", "Cái", "100", ""),
            ("T2", "Item 2", "dich vu", "Cái", "100", ""),
            ("T3", "Item 3", "Service", "Cái", "100", ""),
            ("T4", "Item 4", "Chi phí ngoài", "Cái", "100", ""),
            ("T5", "Item 5", "CHI PHÍ", "Cái", "100", ""),
            ("T6", "Item 6", "expense", "Cái", "100", ""),
            ("T7", "Item 7", "", "Cái", "100", ""), // empty defaults to service
        });

        var result = await _service.ParseImportFileAsync(ms, "test.xlsx", CancellationToken.None);

        Assert.Equal(7, result.ValidRows);
        Assert.Equal("service", result.Rows[0].Type);
        Assert.Equal("service", result.Rows[1].Type);
        Assert.Equal("service", result.Rows[2].Type);
        Assert.Equal("expense", result.Rows[3].Type);
        Assert.Equal("expense", result.Rows[4].Type);
        Assert.Equal("expense", result.Rows[5].Type);
        Assert.Equal("service", result.Rows[6].Type);
    }

    [Fact]
    public async Task ParseImportFileAsync_InvalidPrice_FlagsError()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("DV-AM", "Giá âm", "Dịch vụ", "Gói", "-500000", ""),
            ("DV-CHU", "Giá bằng chữ", "Dịch vụ", "Gói", "mot trieu", ""),
        });

        var result = await _service.ParseImportFileAsync(ms, "test.xlsx", CancellationToken.None);

        Assert.Equal(2, result.ErrorRows);
        Assert.Contains("lớn hơn hoặc bằng 0", result.Rows[0].ErrorMessage);
        Assert.Contains("không đúng định dạng", result.Rows[1].ErrorMessage);
    }

    [Fact]
    public async Task ParseImportFileAsync_UnsupportedExtension_ThrowsDomainRuleException()
    {
        using var ms = new MemoryStream();
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _service.ParseImportFileAsync(ms, "test.pdf", CancellationToken.None));
    }

    #endregion

    #region Import Batch Tests

    [Fact]
    public async Task ImportBatchAsync_InsertNewItems_InsertsSuccessfully()
    {
        var rows = new List<ServiceExpenseImportRowDto>
        {
            new(1, "DV-TEST-1", "Dịch vụ Test 1", "service", "Chuyến", 1000000m, "Ghi chú 1", true, null, false),
            new(2, "CP-TEST-2", "Chi phí Test 2", "expense", "Gói", 2000000m, "Ghi chú 2", true, null, false),
        };

        var request = new ServiceExpenseImportBatchRequest(rows, OverwriteExisting: false);
        var result = await _service.ImportBatchAsync(request, CancellationToken.None);

        Assert.Equal(2, result.TotalProcessed);
        Assert.Equal(2, result.InsertedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(0, result.SkippedCount);

        var item1 = await _db.ServiceExpenseItems.FirstOrDefaultAsync(s => s.Code == "DV-TEST-1");
        Assert.NotNull(item1);
        Assert.Equal("Dịch vụ Test 1", item1.Name);
        Assert.Equal("service", item1.Type);
        Assert.Equal("Chuyến", item1.Unit);
        Assert.Equal(1000000m, item1.ReferencePrice);
        Assert.True(item1.IsActive);

        var item2 = await _db.ServiceExpenseItems.FirstOrDefaultAsync(s => s.Code == "CP-TEST-2");
        Assert.NotNull(item2);
        Assert.Equal("expense", item2.Type);
    }

    [Fact]
    public async Task ImportBatchAsync_ExistingItem_OverwriteFalse_Skips()
    {
        _db.ServiceExpenseItems.Add(new ServiceExpenseItem
        {
            Code = "DV-OLD",
            Name = "Tên cũ ban đầu",
            Type = "service",
            Unit = "Lần",
            ReferencePrice = 500000m,
            IsActive = true
        });
        await _db.SaveChangesAsync();

        var rows = new List<ServiceExpenseImportRowDto>
        {
            new(1, "DV-OLD", "Tên mới cố tình sửa", "service", "Lần", 999999m, null, true, null, true),
        };

        var request = new ServiceExpenseImportBatchRequest(rows, OverwriteExisting: false);
        var result = await _service.ImportBatchAsync(request, CancellationToken.None);

        Assert.Equal(1, result.TotalProcessed);
        Assert.Equal(0, result.InsertedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(1, result.SkippedCount);

        var dbItem = await _db.ServiceExpenseItems.FirstAsync(s => s.Code == "DV-OLD");
        Assert.Equal("Tên cũ ban đầu", dbItem.Name);
        Assert.Equal(500000m, dbItem.ReferencePrice);
    }

    [Fact]
    public async Task ImportBatchAsync_ExistingItem_OverwriteTrue_UpdatesSuccessfully()
    {
        _db.ServiceExpenseItems.Add(new ServiceExpenseItem
        {
            Code = "DV-TO-UPDATE",
            Name = "Tên trước khi cập nhật",
            Type = "service",
            Unit = "Lần",
            ReferencePrice = 500000m,
            IsActive = true
        });
        await _db.SaveChangesAsync();

        var rows = new List<ServiceExpenseImportRowDto>
        {
            new(1, "DV-TO-UPDATE", "Tên sau khi cập nhật thành công", "expense", "Gói", 8500000m, "Đã cập nhật", true, null, true),
        };

        var request = new ServiceExpenseImportBatchRequest(rows, OverwriteExisting: true);
        var result = await _service.ImportBatchAsync(request, CancellationToken.None);

        Assert.Equal(1, result.TotalProcessed);
        Assert.Equal(0, result.InsertedCount);
        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(0, result.SkippedCount);

        var dbItem = await _db.ServiceExpenseItems.FirstAsync(s => s.Code == "DV-TO-UPDATE");
        Assert.Equal("Tên sau khi cập nhật thành công", dbItem.Name);
        Assert.Equal("expense", dbItem.Type);
        Assert.Equal("Gói", dbItem.Unit);
        Assert.Equal(8500000m, dbItem.ReferencePrice);
        Assert.Equal("Đã cập nhật", dbItem.Description);
    }

    #endregion

    #region Controller Endpoints Integration Tests

    [Fact]
    public async Task Controller_DownloadImportTemplate_ReturnsFileResult()
    {
        var result = await _controller.DownloadImportTemplate(CancellationToken.None);
        var fileResult = Assert.IsType<FileContentResult>(result);

        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileResult.ContentType);
        Assert.Equal("mau-import-dich-vu-chi-phi.xlsx", fileResult.FileDownloadName);
        Assert.NotEmpty(fileResult.FileContents);
    }

    [Fact]
    public async Task Controller_ParseImportFile_EmptyFile_ReturnsBadRequest()
    {
        var result = await _controller.ParseImportFile(null, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Controller_ParseImportFile_ValidFile_ReturnsOk()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("DV-API-1", "Dịch vụ qua API", "Dịch vụ", "Chuyến", "5000000", "Ghi chú"),
        });

        var file = new FormFile(ms, 0, ms.Length, "file", "test.xlsx")
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
        };

        var result = await _controller.ParseImportFile(file, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var parseResult = Assert.IsType<ServiceExpenseImportParseResultDto>(okResult.Value);

        Assert.Equal(1, parseResult.TotalRows);
        Assert.Equal(1, parseResult.ValidRows);
    }

    [Fact]
    public async Task Controller_ImportBatch_EmptyRows_ReturnsBadRequest()
    {
        var request = new ServiceExpenseImportBatchRequest([]);
        var result = await _controller.ImportBatch(request, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Controller_ImportBatch_ValidRows_ReturnsOkResult()
    {
        var rows = new List<ServiceExpenseImportRowDto>
        {
            new(1, "DV-API-BATCH", "Dịch vụ Batch", "service", "Ca", 3000000m, null, true, null, false),
        };

        var request = new ServiceExpenseImportBatchRequest(rows);
        var result = await _controller.ImportBatch(request, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var importResult = Assert.IsType<ServiceExpenseImportResultDto>(okResult.Value);

        Assert.Equal(1, importResult.InsertedCount);
    }

    [Fact]
    public async Task Controller_ExportExcel_DefaultAndFiltered_ReturnsValidXlsxWithExpectedColumnsAndFormat()
    {
        _db.ServiceExpenseItems.AddRange(
            new ServiceExpenseItem
            {
                Code = "DV-VC-01",
                Name = "Vận chuyển thiết bị công trình",
                Type = "service",
                Unit = "Chuyến",
                ReferencePrice = 3500000m,
                Description = "Giao nhận tận công trường",
                IsActive = true,
                SortOrder = 2,
            },
            new ServiceExpenseItem
            {
                Code = "CP-KP-01",
                Name = "Chi phí kiểm định an toàn",
                Type = "expense",
                Unit = "Lần",
                ReferencePrice = 15000m,
                Description = "Kiểm định định kỳ",
                IsActive = true,
                SortOrder = 1,
            },
            new ServiceExpenseItem
            {
                Code = "DV-OLD-01",
                Name = "Dịch vụ thầu phụ cũ",
                Type = "service",
                Unit = "Gói",
                ReferencePrice = null,
                Description = null,
                IsActive = false,
                SortOrder = 3,
            },
            new ServiceExpenseItem
            {
                Code = "DEL-SVC-01",
                Name = "Dịch vụ đã xóa mềm",
                Type = "service",
                Unit = "Gói",
                IsActive = false,
                DeletedAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            });
        await _db.SaveChangesAsync();

        // 1. Default (all non-deleted, ordered by SortOrder then Code)
        var allResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(ct: CancellationToken.None));
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", allResult.ContentType);
        Assert.StartsWith("danh-muc-dich-vu-chi-phi-", allResult.FileDownloadName);
        Assert.EndsWith(".xlsx", allResult.FileDownloadName);

        using (var ms = new MemoryStream(allResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheet("Dich vu & Chi phi");
            var expectedHeaders = new[]
            {
                "STT", "Mã", "Tên dịch vụ / chi phí", "Phân loại",
                "Đơn vị tính", "Đơn giá tham chiếu (VNĐ)", "Ghi chú", "Trạng thái",
            };

            for (var col = 0; col < expectedHeaders.Length; col++)
            {
                var headerCell = sheet.Cell(1, col + 1);
                Assert.Equal(expectedHeaders[col], headerCell.GetString());
                Assert.True(headerCell.Style.Font.Bold);
                Assert.Equal(XLColor.FromHtml("#1F4E79").Color, headerCell.Style.Fill.BackgroundColor.Color);
            }

            Assert.Equal(4, sheet.LastRowUsed()!.RowNumber());

            // Row 2: SortOrder = 1 -> CP-KP-01
            Assert.Equal(1, sheet.Cell(2, 1).GetValue<int>());
            Assert.Equal("CP-KP-01", sheet.Cell(2, 2).GetString());
            Assert.Equal("Chi phí kiểm định an toàn", sheet.Cell(2, 3).GetString());
            Assert.Equal("Chi phí ngoài", sheet.Cell(2, 4).GetString());
            Assert.Equal("Lần", sheet.Cell(2, 5).GetString());
            Assert.Equal(15000m, sheet.Cell(2, 6).GetValue<decimal>());
            Assert.Equal("#,##0", sheet.Cell(2, 6).Style.NumberFormat.Format);
            Assert.Equal("Kiểm định định kỳ", sheet.Cell(2, 7).GetString());
            Assert.Equal("Đang dùng", sheet.Cell(2, 8).GetString());

            // Row 3: SortOrder = 2 -> DV-VC-01
            Assert.Equal("DV-VC-01", sheet.Cell(3, 2).GetString());
            Assert.Equal("Dịch vụ", sheet.Cell(3, 4).GetString());
            Assert.Equal(3500000m, sheet.Cell(3, 6).GetValue<decimal>());
            Assert.Equal("#,##0", sheet.Cell(3, 6).Style.NumberFormat.Format);

            // Row 4: SortOrder = 3 -> DV-OLD-01 (inactive, null price & description)
            Assert.Equal("DV-OLD-01", sheet.Cell(4, 2).GetString());
            Assert.True(sheet.Cell(4, 6).IsEmpty());
            Assert.Equal(string.Empty, sheet.Cell(4, 7).GetString());
            Assert.Equal("Ngừng sử dụng", sheet.Cell(4, 8).GetString());
        }

        // 2. Filter by search (unaccented Vietnamese)
        var searchResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(search: "van chuyen", ct: CancellationToken.None));
        using (var ms = new MemoryStream(searchResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("DV-VC-01", sheet.Cell(2, 2).GetString());
        }

        // 3. Filter by search (accented)
        var accentedResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(search: "kiểm định", ct: CancellationToken.None));
        using (var ms = new MemoryStream(accentedResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("CP-KP-01", sheet.Cell(2, 2).GetString());
        }

        // 4. Filter by type = "expense"
        var expenseResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(type: "expense", ct: CancellationToken.None));
        using (var ms = new MemoryStream(expenseResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("CP-KP-01", sheet.Cell(2, 2).GetString());
        }

        // 5. Filter by isActive = false
        var inactiveResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(isActive: false, ct: CancellationToken.None));
        using (var ms = new MemoryStream(inactiveResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("DV-OLD-01", sheet.Cell(2, 2).GetString());
        }

        // 6. Filter by type = "service" & isActive = true
        var activeServiceResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(type: "service", isActive: true, ct: CancellationToken.None));
        using (var ms = new MemoryStream(activeServiceResult.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var sheet = wb.Worksheets.First();
            Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
            Assert.Equal("DV-VC-01", sheet.Cell(2, 2).GetString());
        }
    }

    [Fact]
    public async Task ExportExcel_RoundTripParseEditAndReImport_PreservesAndUpdatesCorrectly()
    {
        _db.ServiceExpenseItems.AddRange(
            new ServiceExpenseItem
            {
                Code = "CP-15K",
                Name = "Chi phí mẫu 15K",
                Type = "expense",
                Unit = "Lần",
                ReferencePrice = 15000m,
                Description = "Chi phí nhỏ",
                IsActive = true,
                SortOrder = 1,
            },
            new ServiceExpenseItem
            {
                Code = "DV-3M5",
                Name = "Dịch vụ lắp đặt 3.5M",
                Type = "service",
                Unit = "Gói",
                ReferencePrice = 3500000m,
                Description = "Thi công trọn gói",
                IsActive = true,
                SortOrder = 2,
            });
        await _db.SaveChangesAsync();

        var exportResult = Assert.IsType<FileContentResult>(
            await _controller.ExportExcel(ct: CancellationToken.None));

        // 1. Parse exported file directly -> must keep 15000m (NOT 15) and 3500000m
        using (var ms = new MemoryStream(exportResult.FileContents))
        {
            var parsed = await _service.ParseImportFileAsync(ms, exportResult.FileDownloadName, CancellationToken.None);
            Assert.Equal(2, parsed.TotalRows);
            Assert.Equal(2, parsed.ValidRows);
            Assert.Equal(0, parsed.ErrorRows);
            Assert.Equal(2, parsed.ExistingRows);

            var row1 = parsed.Rows.Single(r => r.Code == "CP-15K");
            Assert.Equal(15000m, row1.ReferencePrice);
            Assert.Equal("expense", row1.Type);
            Assert.Equal("Lần", row1.Unit);
            Assert.Equal("Chi phí nhỏ", row1.Description);
            Assert.True(row1.IsValid);
            Assert.True(row1.IsExisting);

            var row2 = parsed.Rows.Single(r => r.Code == "DV-3M5");
            Assert.Equal(3500000m, row2.ReferencePrice);
            Assert.Equal("service", row2.Type);
            Assert.Equal("Gói", row2.Unit);
            Assert.Equal("Thi công trọn gói", row2.Description);
            Assert.True(row2.IsValid);
            Assert.True(row2.IsExisting);
        }

        // 2. Edit exported file (name + formatted prices) and re-import with OverwriteExisting = true
        using var editedStream = new MemoryStream();
        using (var srcStream = new MemoryStream(exportResult.FileContents))
        using (var wb = new XLWorkbook(srcStream))
        {
            var sheet = wb.Worksheet("Dich vu & Chi phi");
            sheet.Cell(2, 3).Value = "Chi phí mẫu 5K (Đã sửa)";
            sheet.Cell(2, 6).Value = "5,000";
            sheet.Cell(3, 3).Value = "Dịch vụ lắp đặt 2.45M (Đã sửa)";
            sheet.Cell(3, 6).Value = 2450000m;
            wb.SaveAs(editedStream);
        }
        editedStream.Position = 0;

        var reparsed = await _service.ParseImportFileAsync(editedStream, exportResult.FileDownloadName, CancellationToken.None);
        Assert.Equal(2, reparsed.ValidRows);
        Assert.Equal(5000m, reparsed.Rows.Single(r => r.Code == "CP-15K").ReferencePrice);
        Assert.Equal(2450000m, reparsed.Rows.Single(r => r.Code == "DV-3M5").ReferencePrice);

        var batchResult = await _service.ImportBatchAsync(
            new ServiceExpenseImportBatchRequest(reparsed.Rows, OverwriteExisting: true),
            CancellationToken.None);

        Assert.Equal(0, batchResult.InsertedCount);
        Assert.Equal(2, batchResult.UpdatedCount);

        var updated1 = await _db.ServiceExpenseItems.AsNoTracking().FirstAsync(s => s.Code == "CP-15K");
        Assert.Equal("Chi phí mẫu 5K (Đã sửa)", updated1.Name);
        Assert.Equal(5000m, updated1.ReferencePrice);

        var updated2 = await _db.ServiceExpenseItems.AsNoTracking().FirstAsync(s => s.Code == "DV-3M5");
        Assert.Equal("Dịch vụ lắp đặt 2.45M (Đã sửa)", updated2.Name);
        Assert.Equal(2450000m, updated2.ReferencePrice);
    }

    [Fact]
    public async Task ParseImportFileAsync_FormattedPrices_ParsesThousandsAndDecimalsCorrectly()
    {
        using var ms = CreateTestExcelStream(new[]
        {
            ("P-5K", "Item 5K", "Dịch vụ", "Cái", "5,000", ""),
            ("P-15K", "Item 15K", "Dịch vụ", "Cái", "15,000", ""),
            ("P-95K", "Item 95K", "Dịch vụ", "Cái", "95,000", ""),
            ("P-2M45", "Item 2.45M", "Dịch vụ", "Cái", "2,450,000", ""),
            ("P-2M45-VN", "Item 2.45M VN", "Dịch vụ", "Cái", "2.450.000", ""),
            ("P-DEC-US", "Item 125K.50", "Dịch vụ", "Cái", "125,000.50", ""),
            ("P-DEC-VN", "Item 125K,50", "Dịch vụ", "Cái", "125.000,50", ""),
        });

        var result = await _service.ParseImportFileAsync(ms, "formatted_prices.xlsx", CancellationToken.None);

        Assert.Equal(7, result.ValidRows);
        Assert.Equal(0, result.ErrorRows);
        Assert.Equal(5000m, result.Rows[0].ReferencePrice);
        Assert.Equal(15000m, result.Rows[1].ReferencePrice);
        Assert.Equal(95000m, result.Rows[2].ReferencePrice);
        Assert.Equal(2450000m, result.Rows[3].ReferencePrice);
        Assert.Equal(2450000m, result.Rows[4].ReferencePrice);
        Assert.Equal(125000.50m, result.Rows[5].ReferencePrice);
        Assert.Equal(125000.50m, result.Rows[6].ReferencePrice);
    }

    #endregion

    #region Helper

    private static MemoryStream CreateTestExcelStream((string Code, string Name, string Type, string Unit, string Price, string Note)[] rows)
    {
        var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Data");

        sheet.Cell(1, 1).Value = "Mã (*)";
        sheet.Cell(1, 2).Value = "Tên dịch vụ / chi phí (*)";
        sheet.Cell(1, 3).Value = "Phân loại (*) [Dịch vụ / Chi phí ngoài]";
        sheet.Cell(1, 4).Value = "Đơn vị tính (*)";
        sheet.Cell(1, 5).Value = "Đơn giá tham chiếu";
        sheet.Cell(1, 6).Value = "Ghi chú";

        for (var i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            var rowIdx = i + 2;
            sheet.Cell(rowIdx, 1).Value = r.Code;
            sheet.Cell(rowIdx, 2).Value = r.Name;
            sheet.Cell(rowIdx, 3).Value = r.Type;
            sheet.Cell(rowIdx, 4).Value = r.Unit;
            sheet.Cell(rowIdx, 5).Value = r.Price;
            sheet.Cell(rowIdx, 6).Value = r.Note;
        }

        var ms = new MemoryStream();
        workbook.SaveAs(ms);
        ms.Position = 0;
        return ms;
    }

    #endregion
}
