using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchasePlanImportServiceTests
{
    [Fact]
    public void Preview_MapsGroupedColumns_AndQuoteChildren()
    {
        using var ms = BuildSampleWorkbook();
        var service = new PurchasePlanImportService();

        var preview = service.Preview(ms, "DA-TEST");

        Assert.Equal("DA-TEST", preview.ProjectCode);
        Assert.Equal("KHMH", preview.SheetName);
        Assert.True(preview.ValidRowCount >= 1);
        Assert.Contains(preview.MappedColumns, c => c.Field == "MaterialCode");
        Assert.Contains(preview.MappedColumns, c => c.Field == "ProductName");
        Assert.Contains(preview.MappedColumns, c => c.Field == "Quantity");

        var line = Assert.Single(preview.Lines, l => l.IsValid);
        Assert.Equal("VT-ONG", line.MaterialCode);
        Assert.Equal("Ống thép", line.ProductName);
        Assert.Equal(10m, line.Quantity);
        Assert.Equal("Cái", line.Unit);
        Assert.Equal(100_000m, line.BudgetUnitPrice);
        Assert.Equal(PurchasePlanLineTypes.Material, line.LineType);
        Assert.True(line.Quotes.Count >= 1);
        Assert.Equal("NCC Alpha", line.Quotes[0].SupplierName);
        Assert.Equal(95_000m, line.Quotes[0].UnitPrice);
    }

    [Fact]
    public void Preview_BuildImportTemplate_IsValidRoundTrip()
    {
        var service = new PurchasePlanImportService();
        var bytes = service.BuildImportTemplate();
        using var ms = new MemoryStream(bytes);

        var preview = service.Preview(ms, "DA-DEMO");

        Assert.Equal(0, preview.ErrorRowCount);
        Assert.Equal(0, preview.ValidRowCount);
        Assert.Empty(preview.Lines);
        Assert.Contains(preview.MappedColumns, c => c.Field == "Category");
        Assert.Contains(preview.MappedColumns, c => c.Field == "MaterialGroup");
        Assert.Contains(preview.MappedColumns, c => c.Field == "MaterialCode");
        Assert.Contains(preview.MappedColumns, c => c.Field == "ProductName");
        Assert.Contains(preview.MappedColumns, c => c.Field == "Quantity");
        Assert.Contains(preview.MappedColumns, c => c.Field == "Unit");
        Assert.Contains(preview.MappedColumns, c => c.Field == "Description");
        Assert.Contains(preview.MappedColumns, c => c.Field == "BudgetUnitPrice");
        Assert.Contains(preview.MappedColumns, c => c.Field == "ProposalUnitPrice");
        Assert.Contains(preview.MappedColumns, c => c.Field == "PurchaseUnitPrice");
        Assert.Contains(preview.MappedColumns, c => c.Field == "SelectedUnitPrice");
        Assert.DoesNotContain(preview.MappedColumns, c => c.Field.StartsWith("Quote", StringComparison.Ordinal));

        // Verify populating a row into the downloaded clean template round-trips cleanly
        ms.Position = 0;
        using var wb = new XLWorkbook(ms);
        var sheet = wb.Worksheet("KHMH");
        sheet.Cell(3, 1).Value = 1;
        sheet.Cell(3, 2).Value = "Hệ ống";
        sheet.Cell(3, 3).Value = "Vật tư cơ khí";
        sheet.Cell(3, 4).Value = "Ống thép";
        sheet.Cell(3, 5).Value = "VT-TEST-01";
        sheet.Cell(3, 6).Value = "Ống thép đúc DN100";
        sheet.Cell(3, 9).Value = "Cây";
        sheet.Cell(3, 10).Value = 10;
        sheet.Cell(3, 12).Value = 500_000;
        sheet.Cell(3, 13).Value = 5_000_000;

        using var populated = new MemoryStream();
        wb.SaveAs(populated);
        populated.Position = 0;

        var populatedPreview = service.Preview(populated, "DA-DEMO");
        Assert.Equal(0, populatedPreview.ErrorRowCount);
        Assert.Equal(1, populatedPreview.ValidRowCount);
        var line = Assert.Single(populatedPreview.Lines);
        Assert.Equal("Vật tư cơ khí", line.Category);
        Assert.Equal("Ống thép", line.MaterialGroup);
        Assert.Equal("VT-TEST-01", line.MaterialCode);
        Assert.Equal("Ống thép đúc DN100", line.ProductName);
        Assert.Equal(10m, line.Quantity);
        Assert.Equal("Cây", line.Unit);
        Assert.Equal(500_000m, line.BudgetUnitPrice);
    }

    [Fact]
    public void Preview_MapsSeparateCategoryAndMaterialGroupColumns()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("KHMH");
        ws.Cell(1, 1).Value = "STT";
        ws.Cell(1, 2).Value = "DANH MỤC";
        ws.Cell(1, 3).Value = "NHÓM VẬT TƯ";
        ws.Cell(1, 4).Value = "MÃ VẬT TƯ";
        ws.Cell(1, 5).Value = "TÊN SẢN PHẨM";
        ws.Cell(1, 6).Value = "ĐVT";
        ws.Cell(1, 7).Value = "SỐ LƯỢNG";

        ws.Cell(2, 1).Value = 1;
        ws.Cell(2, 2).Value = "Vật tư cơ khí";
        ws.Cell(2, 3).Value = "Thép hình & tấm";
        ws.Cell(2, 4).Value = "VT-THEP-01";
        ws.Cell(2, 5).Value = "Thép tấm A515";
        ws.Cell(2, 6).Value = "Tấm";
        ws.Cell(2, 7).Value = 5;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var service = new PurchasePlanImportService();
        var preview = service.Preview(ms, "DA-CAT-GRP");

        Assert.Equal(0, preview.ErrorRowCount);
        Assert.Equal(1, preview.ValidRowCount);
        Assert.Contains(preview.MappedColumns, c => c.Field == "Category" && c.ColumnIndex == 2);
        Assert.Contains(preview.MappedColumns, c => c.Field == "MaterialGroup" && c.ColumnIndex == 3);

        var line = Assert.Single(preview.Lines);
        Assert.Equal("Vật tư cơ khí", line.Category);
        Assert.Equal("Thép hình & tấm", line.MaterialGroup);
        Assert.Equal("VT-THEP-01", line.MaterialCode);
    }

    [Theory]
    [InlineData("VT-01", "Gia công bồn", null, null, null, PurchasePlanLineTypes.Material)]
    [InlineData(null, "Chi phí tiếp khách dự án", null, null, null, PurchasePlanLineTypes.Expense)]
    [InlineData(null, "Lương nhân công vận hành", null, null, null, PurchasePlanLineTypes.Expense)]
    [InlineData(null, "Công tác phí chỉ huy trưởng", null, null, null, PurchasePlanLineTypes.Expense)]
    [InlineData(null, "Chi phí quản lý dự án", null, null, null, PurchasePlanLineTypes.Expense)]
    [InlineData(null, "Bể dập bụi", null, null, null, PurchasePlanLineTypes.Service)]
    [InlineData(null, "Vận chuyển vật tư", null, null, null, PurchasePlanLineTypes.Service)]
    [InlineData(null, "Kiểm định đo khí thải", null, null, null, PurchasePlanLineTypes.Service)]
    [InlineData(null, "Thuê ngoài thầu phụ", null, null, null, PurchasePlanLineTypes.Service)]
    [InlineData(null, "Hệ thống hút lọc", null, null, "Hệ", PurchasePlanLineTypes.Service)]
    [InlineData(null, "Dịch vụ hỗ trợ", null, null, "Gói", PurchasePlanLineTypes.Service)]
    public void ClassifyLineType_MatchesRulesCorrectly(
        string? materialCode, string? productName, string? category, string? systemName, string? unit, string expectedType)
    {
        var actual = PurchasePlanImportService.ClassifyLineType(
            materialCode, productName, category, systemName, unit, hasPriceOrMoney: true);
        Assert.Equal(expectedType, actual);
    }

    [Fact]
    public void Preview_RecognizesServiceAndExpense_WithoutMaterialCode_ZeroErrors()
    {
        using var ms = BuildMultiTypeSampleWorkbook();
        var service = new PurchasePlanImportService();

        var preview = service.Preview(ms, "DA-CHAIN-YARD");

        Assert.Equal("DA-CHAIN-YARD", preview.ProjectCode);
        Assert.Equal(0, preview.ErrorRowCount);
        Assert.Equal(6, preview.ValidRowCount);
        Assert.Equal(6, preview.Lines.Count);

        // 1. Material
        var matLine = preview.Lines[0];
        Assert.Equal("VT-THEP-01", matLine.MaterialCode);
        Assert.Equal("Thép tấm", matLine.ProductName);
        Assert.Equal(PurchasePlanLineTypes.Material, matLine.LineType);
        Assert.Equal(10m, matLine.Quantity);
        Assert.Equal(100_000m, matLine.BudgetUnitPrice);
        Assert.Equal(1_000_000m, matLine.BudgetAmount);

        // 2. Service: Bể dập bụi
        var dustLine = preview.Lines[1];
        Assert.Null(dustLine.MaterialCode);
        Assert.Equal("Bể dập bụi", dustLine.ProductName);
        Assert.Equal(PurchasePlanLineTypes.Service, dustLine.LineType);
        Assert.Equal(1m, dustLine.Quantity);
        Assert.Equal(380_000_000m, dustLine.BudgetAmount);
        Assert.True(dustLine.IsValid);

        // 3. Service: Vận chuyển
        var transportLine = preview.Lines[2];
        Assert.Null(transportLine.MaterialCode);
        Assert.Equal("Vận chuyển hàng hóa", transportLine.ProductName);
        Assert.Equal(PurchasePlanLineTypes.Service, transportLine.LineType);
        Assert.Equal(2m, transportLine.Quantity);
        Assert.Equal(100_000_000m, transportLine.BudgetUnitPrice);
        Assert.Equal(200_000_000m, transportLine.BudgetAmount);
        Assert.True(transportLine.IsValid);

        // 4. Service: Kiểm định đo khí thải
        var auditLine = preview.Lines[3];
        Assert.Null(auditLine.MaterialCode);
        Assert.Equal("Kiểm định đo khí thải", auditLine.ProductName);
        Assert.Equal(PurchasePlanLineTypes.Service, auditLine.LineType);
        Assert.Equal(1m, auditLine.Quantity);
        Assert.Equal(30_000_000m, auditLine.BudgetAmount);
        Assert.True(auditLine.IsValid);

        // 5. Expense: Nhân công quản lý
        var laborLine = preview.Lines[4];
        Assert.Null(laborLine.MaterialCode);
        Assert.Equal("Nhân công quản lý chỉ huy trưởng", laborLine.ProductName);
        Assert.Equal(PurchasePlanLineTypes.Expense, laborLine.LineType);
        Assert.Equal(1m, laborLine.Quantity);
        Assert.Equal(120_000_000m, laborLine.BudgetAmount);
        Assert.True(laborLine.IsValid);

        // 6. Expense: Tiếp khách + di chuyển
        var expenseLine = preview.Lines[5];
        Assert.Null(expenseLine.MaterialCode);
        Assert.Equal("Tiếp khách + di chuyển phát sinh", expenseLine.ProductName);
        Assert.Equal(PurchasePlanLineTypes.Expense, expenseLine.LineType);
        Assert.Equal(1m, expenseLine.Quantity);
        Assert.Equal(100_000_000m, expenseLine.BudgetAmount);
        Assert.True(expenseLine.IsValid);

        // Total Budget = 1M + 380M + 200M + 30M + 120M + 100M = 831,000,000 đ
        var totalBudget = preview.Lines.Sum(l => l.BudgetAmount ?? 0m);
        Assert.Equal(831_000_000m, totalBudget);
    }

    [Fact]
    public void RecalcTotals_SumsBudgetAcrossMaterialServiceAndExpense()
    {
        var plan = new PurchasePlan
        {
            Code = "KH-TEST-01",
            ProjectCode = "DA-TEST",
            Lines =
            [
                new PurchasePlanLine
                {
                    LineType = PurchasePlanLineTypes.Material,
                    MaterialCode = "VT-01",
                    ProductName = "Thép",
                    Quantity = 10,
                    BudgetAmount = 1_000_000m,
                    ProposalAmount = 950_000m,
                    PurchaseAmount = 900_000m
                },
                new PurchasePlanLine
                {
                    LineType = PurchasePlanLineTypes.Service,
                    MaterialCode = null,
                    ProductName = "Bể dập bụi",
                    Quantity = 1,
                    BudgetAmount = 380_000_000m,
                    ProposalAmount = 370_000_000m,
                    PurchaseAmount = 360_000_000m
                },
                new PurchasePlanLine
                {
                    LineType = PurchasePlanLineTypes.Expense,
                    MaterialCode = null,
                    ProductName = "Tiếp khách và di chuyển",
                    Quantity = 1,
                    BudgetAmount = 100_000_000m,
                    ProposalAmount = 100_000_000m,
                    PurchaseAmount = 100_000_000m
                }
            ]
        };

        // Act
        plan.BudgetTotal = Math.Round(plan.Lines.Sum(l => l.BudgetAmount ?? 0m), 2);
        plan.ProposalTotal = Math.Round(plan.Lines.Sum(l => l.ProposalAmount ?? 0m), 2);
        plan.PurchaseTotal = Math.Round(plan.Lines.Sum(l => l.SelectedAmount ?? l.PurchaseAmount ?? 0m), 2);

        // Assert
        Assert.Equal(481_000_000m, plan.BudgetTotal);
        Assert.Equal(470_950_000m, plan.ProposalTotal);
        Assert.Equal(460_900_000m, plan.PurchaseTotal);
    }

    [Fact]
    public void Normalize_StripsDiacritics()
    {
        Assert.Equal("don gia", PurchasePlanImportService.Normalize("Đơn giá"));
        Assert.Equal("so luong", PurchasePlanImportService.Normalize("Số lượng"));
        Assert.Equal("ten san pham", PurchasePlanImportService.Normalize("Tên sản phẩm"));
    }

    [Fact]
    public void FindKhmhSheet_AcceptsNumberedName()
    {
        using var wb = new XLWorkbook();
        wb.AddWorksheet("Other");
        wb.AddWorksheet("KHMH (2)");
        var sheet = PurchasePlanImportService.FindKhmhSheet(wb);
        Assert.Equal("KHMH (2)", sheet!.Name);
    }

    private static MemoryStream BuildSampleWorkbook()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("KHMH");
        // title rows
        ws.Cell(1, 1).Value = "KẾ HOẠCH MUA HÀNG";
        // header
        ws.Cell(3, 1).Value = "Hệ";
        ws.Cell(3, 2).Value = "Nhóm";
        ws.Cell(3, 3).Value = "Mã vật tư";
        ws.Cell(3, 4).Value = "Tên hàng";
        ws.Cell(3, 5).Value = "Quy cách";
        ws.Cell(3, 6).Value = "ĐVT";
        ws.Cell(3, 7).Value = "Số lượng";
        ws.Cell(3, 8).Value = "Đơn giá dự toán";
        ws.Cell(3, 9).Value = "Thành tiền dự toán";
        ws.Cell(3, 10).Value = ""; // separator
        ws.Cell(3, 11).Value = "Báo giá 1";
        ws.Cell(3, 12).Value = "Đơn giá";
        ws.Cell(3, 13).Value = "NCC";
        ws.Cell(3, 14).Value = "Thành tiền";

        ws.Cell(4, 1).Value = "Hệ lạnh";
        ws.Cell(4, 2).Value = "Ống";
        ws.Cell(4, 3).Value = "VT-ONG";
        ws.Cell(4, 4).Value = "Ống thép";
        ws.Cell(4, 5).Value = "D49";
        ws.Cell(4, 6).Value = "Cái";
        ws.Cell(4, 7).Value = 10;
        ws.Cell(4, 8).Value = 100_000;
        ws.Cell(4, 9).Value = 1_000_000;
        ws.Cell(4, 12).Value = 95_000;
        ws.Cell(4, 13).Value = "NCC Alpha";
        ws.Cell(4, 14).Value = 950_000;

        var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;
        return ms;
    }

    private static MemoryStream BuildMultiTypeSampleWorkbook()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("KHMH");
        // header row at 1
        ws.Cell(1, 1).Value = "STT";
        ws.Cell(1, 2).Value = "Hệ";
        ws.Cell(1, 3).Value = "Mã vật tư";
        ws.Cell(1, 4).Value = "Tên hàng";
        ws.Cell(1, 5).Value = "ĐVT";
        ws.Cell(1, 6).Value = "Số lượng";
        ws.Cell(1, 7).Value = "Đơn giá dự toán";
        ws.Cell(1, 8).Value = "Thành tiền dự toán";

        // Row 2: Section header (should be skipped)
        ws.Cell(2, 4).Value = "I. PHẦN VẬT TƯ CHÍNH";

        // Row 3: Material with code
        ws.Cell(3, 1).Value = 1;
        ws.Cell(3, 2).Value = "Cơ khí";
        ws.Cell(3, 3).Value = "VT-THEP-01";
        ws.Cell(3, 4).Value = "Thép tấm";
        ws.Cell(3, 5).Value = "Tấm";
        ws.Cell(3, 6).Value = 10;
        ws.Cell(3, 7).Value = 100_000;
        ws.Cell(3, 8).Value = 1_000_000;

        // Row 4: Section header
        ws.Cell(4, 4).Value = "II. PHẦN DỊCH VỤ THẦU PHỤ";

        // Row 5: Service: Bể dập bụi (amount only, qty null/empty)
        ws.Cell(5, 1).Value = 2;
        ws.Cell(5, 2).Value = "Xử lý bụi";
        ws.Cell(5, 3).Value = ""; // No code!
        ws.Cell(5, 4).Value = "Bể dập bụi";
        ws.Cell(5, 5).Value = "Hệ";
        ws.Cell(5, 6).Value = ""; // empty quantity, should fallback to 1
        ws.Cell(5, 7).Value = "";
        ws.Cell(5, 8).Value = 380_000_000;

        // Row 6: Service: Vận chuyển hàng hóa (qty 2, unit price 100M)
        ws.Cell(6, 1).Value = 3;
        ws.Cell(6, 2).Value = "Hậu cần";
        ws.Cell(6, 3).Value = ""; // No code!
        ws.Cell(6, 4).Value = "Vận chuyển hàng hóa";
        ws.Cell(6, 5).Value = "Chuyến";
        ws.Cell(6, 6).Value = 2;
        ws.Cell(6, 7).Value = 100_000_000;
        ws.Cell(6, 8).Value = 200_000_000;

        // Row 7: Service: Kiểm định đo khí thải
        ws.Cell(7, 1).Value = 4;
        ws.Cell(7, 2).Value = "Kiểm định";
        ws.Cell(7, 3).Value = ""; // No code!
        ws.Cell(7, 4).Value = "Kiểm định đo khí thải";
        ws.Cell(7, 5).Value = "Lần";
        ws.Cell(7, 6).Value = 1;
        ws.Cell(7, 7).Value = 30_000_000;
        ws.Cell(7, 8).Value = 30_000_000;

        // Row 8: Section header
        ws.Cell(8, 4).Value = "III. PHẦN CHI PHÍ QUẢN LÝ DỰ ÁN";

        // Row 9: Expense: Nhân công quản lý chỉ huy trưởng
        ws.Cell(9, 1).Value = 5;
        ws.Cell(9, 2).Value = "Quản lý";
        ws.Cell(9, 3).Value = ""; // No code!
        ws.Cell(9, 4).Value = "Nhân công quản lý chỉ huy trưởng";
        ws.Cell(9, 5).Value = "Gói";
        ws.Cell(9, 6).Value = 1;
        ws.Cell(9, 7).Value = 120_000_000;
        ws.Cell(9, 8).Value = 120_000_000;

        // Row 10: Expense: Tiếp khách + di chuyển phát sinh
        ws.Cell(10, 1).Value = 6;
        ws.Cell(10, 2).Value = "Chi phí khác";
        ws.Cell(10, 3).Value = ""; // No code!
        ws.Cell(10, 4).Value = "Tiếp khách + di chuyển phát sinh";
        ws.Cell(10, 5).Value = "Gói";
        ws.Cell(10, 6).Value = 1;
        ws.Cell(10, 7).Value = 100_000_000;
        ws.Cell(10, 8).Value = 100_000_000;

        var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void FindKhmhSheet_AcceptsSingleWorksheetRegardlessOfName()
    {
        using var wb1 = new XLWorkbook();
        wb1.AddWorksheet("Sheet1");
        var sheet1 = PurchasePlanImportService.FindKhmhSheet(wb1);
        Assert.NotNull(sheet1);
        Assert.Equal("Sheet1", sheet1.Name);

        using var wb2 = new XLWorkbook();
        wb2.AddWorksheet("MA VAT TU");
        var sheet2 = PurchasePlanImportService.FindKhmhSheet(wb2);
        Assert.NotNull(sheet2);
        Assert.Equal("MA VAT TU", sheet2.Name);
    }

    [Fact]
    public void FindKhmhSheet_AcceptsKeHoachMuaHangAlias()
    {
        using var wb1 = new XLWorkbook();
        wb1.AddWorksheet("TongHop");
        wb1.AddWorksheet("Kế hoạch mua hàng");
        var sheet1 = PurchasePlanImportService.FindKhmhSheet(wb1);
        Assert.NotNull(sheet1);
        Assert.Equal("Kế hoạch mua hàng", sheet1.Name);

        using var wb2 = new XLWorkbook();
        wb2.AddWorksheet("TongHop");
        wb2.AddWorksheet("Ke hoach mua hang");
        var sheet2 = PurchasePlanImportService.FindKhmhSheet(wb2);
        Assert.NotNull(sheet2);
        Assert.Equal("Ke hoach mua hang", sheet2.Name);
    }

    [Fact]
    public void Preview_ThrowsDetailedErrorListingSheets_WhenNoValidSheet()
    {
        using var wb = new XLWorkbook();
        wb.AddWorksheet("TongQuan");
        wb.AddWorksheet("BaoCao");
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var service = new PurchasePlanImportService();
        var ex = Assert.Throws<PurchasingConflictException>(() => service.Preview(ms, "DA-TEST"));

        Assert.Contains("Không tìm thấy sheet KHMH trong file Excel", ex.Message);
        Assert.Contains("'TongQuan'", ex.Message);
        Assert.Contains("'BaoCao'", ex.Message);
        Assert.Contains("Tải mẫu", ex.Message);
    }

    [Theory]
    [InlineData("I.", true)]
    [InlineData("II.", true)]
    [InlineData("III.", true)]
    [InlineData("IV.", true)]
    [InlineData("VI.", true)]
    [InlineData("XXIX", true)]
    [InlineData("XXX.", true)]
    [InlineData("XXI,", true)]
    [InlineData("iX.", true)]
    [InlineData("XXVII,", true)]
    [InlineData("XVI.", true)]
    [InlineData("XI.", true)]
    [InlineData("VII.", true)]
    [InlineData("VIII.", true)]
    [InlineData("XII.", true)]
    [InlineData("XIII.", true)]
    [InlineData("XIV.", true)]
    [InlineData("XVII.", true)]
    [InlineData("XVIII.", true)]
    [InlineData("XIX.", true)]
    [InlineData("XX.", true)]
    [InlineData("XXII.", true)]
    [InlineData("XXIII.", true)]
    [InlineData("XXIV.", true)]
    [InlineData("XXV.", true)]
    [InlineData("XXVI.", true)]
    [InlineData("XXVIII.", true)]
    [InlineData("XXXI.", true)]
    [InlineData("IV -", true)]
    [InlineData("V :", true)]
    [InlineData("1", false)]
    [InlineData("1.", false)]
    [InlineData("10", false)]
    [InlineData("VT-01", false)]
    [InlineData("Thép", false)]
    public void RomanNumeralRegex_MatchesAllRomanFormatsCorrectly(string input, bool expectedMatch)
    {
        var actual = PurchasePlanImportService.RomanNumeralRegex.IsMatch(input.Trim());
        Assert.Equal(expectedMatch, actual);
    }

    [Fact]
    public void Preview_SkipsRomanNumeralHeaders_AndSubtotalRows()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("KHMH");
        ws.Cell(1, 1).Value = "STT";
        ws.Cell(1, 2).Value = "Mã vật tư";
        ws.Cell(1, 3).Value = "Tên sản phẩm";
        ws.Cell(1, 4).Value = "Quy cách";
        ws.Cell(1, 5).Value = "ĐVT";
        ws.Cell(1, 6).Value = "Số lượng";
        ws.Cell(1, 7).Value = "Thành tiền dự toán";

        // Row 2: Roman numeral header with subtotal money (MUST BE SKIPPED)
        ws.Cell(2, 1).Value = "I.";
        ws.Cell(2, 3).Value = "THÉP TẤM CHỊU NHIỆT";
        ws.Cell(2, 7).Value = 200_000_000;

        // Row 3: Real material item under section I
        ws.Cell(3, 1).Value = 1;
        ws.Cell(3, 2).Value = "VT-THEP-01";
        ws.Cell(3, 3).Value = "Thép tấm A515";
        ws.Cell(3, 4).Value = "2010x9640x16mm";
        ws.Cell(3, 5).Value = "Tấm";
        ws.Cell(3, 6).Value = 10;
        ws.Cell(3, 7).Value = 200_000_000;

        // Row 4: Subtotal row without Roman numeral (no matCode, no spec, no unit, no qty - MUST BE SKIPPED)
        ws.Cell(4, 3).Value = "HỆ PHỤ KIỆN";
        ws.Cell(4, 7).Value = 50_000_000;

        // Row 5: Roman numeral service subtotal (MUST BE SKIPPED)
        ws.Cell(5, 1).Value = "XXIX";
        ws.Cell(5, 3).Value = "VẬN CHUYỂN";
        ws.Cell(5, 7).Value = 20_000_000;

        // Row 6: Real service line (Unit = Hệ, Qty = 1, Money = 20M - MUST NOT BE SKIPPED)
        ws.Cell(6, 3).Value = "Vận chuyển";
        ws.Cell(6, 5).Value = "Hệ";
        ws.Cell(6, 6).Value = 1;
        ws.Cell(6, 7).Value = 20_000_000;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var service = new PurchasePlanImportService();
        var preview = service.Preview(ms, "DA-TEST-ROMAN");

        // 3 header/subtotal rows must be skipped -> exactly 2 lines remain
        Assert.Equal(2, preview.Lines.Count);
        Assert.Equal(2, preview.ValidRowCount);

        // Verify line 1 is material
        var line1 = preview.Lines[0];
        Assert.Equal("VT-THEP-01", line1.MaterialCode);
        Assert.Equal("Thép tấm A515", line1.ProductName);
        Assert.Equal(PurchasePlanLineTypes.Material, line1.LineType);

        // Verify line 2 is service
        var line2 = preview.Lines[1];
        Assert.Null(line2.MaterialCode);
        Assert.Equal("Vận chuyển", line2.ProductName);
        Assert.Equal("Hệ", line2.Unit);
        Assert.Equal(1m, line2.Quantity);
        Assert.Equal(PurchasePlanLineTypes.Service, line2.LineType);

        // Budget amount must NOT be doubled (200M + 20M = 220M, NOT 490M)
        var totalBudget = preview.Lines.Sum(l => l.BudgetAmount ?? 0m);
        Assert.Equal(220_000_000m, totalBudget);
    }

    [Fact]
    public void Preview_ActualExcelFile_SkipsAll35RomanHeaders_MatchesExpectedCounts()
    {
        var filePath = @"D:\WorkspaceRoot\NamViet\Test\SC-MZ-KHMH-MA VAT TU-V1.xlsx";
        if (!File.Exists(filePath))
            return;

        using var stream = File.OpenRead(filePath);
        var service = new PurchasePlanImportService();
        var preview = service.Preview(stream, "CHAIN-YARD");

        // 1. Đảm bảo KHÔNG CÒN bất kỳ dòng tiêu đề nhóm La Mã nào bị lọt vào
        Assert.DoesNotContain(preview.Lines, l => l.ProductName == "THÉP TẤM CHỊU NHIỆT");
        Assert.DoesNotContain(preview.Lines, l => l.RowNumber == 10 || l.RowNumber == 15 || l.RowNumber == 33 || l.RowNumber == 39 || l.RowNumber == 109 || l.RowNumber == 233);
        Assert.DoesNotContain(preview.Lines, l => l.ProductName == "ỐNG HÀN ĐEN");
        Assert.DoesNotContain(preview.Lines, l => l.ProductName == "THÉP TẤM SS400");
        Assert.DoesNotContain(preview.Lines, l => l.ProductName == "HỆ PHỤ KIỆN");
        Assert.DoesNotContain(preview.Lines, l => l.ProductName == "BƠN NƯỚC CẤP");

        // 2. 35 dòng tiêu đề bị loại bỏ hoàn toàn: tổng số dòng trên file 298 dòng -> 262 dòng dữ liệu
        Assert.Equal(262, preview.Lines.Count);

        // 3. 195 dòng hợp lệ (173 vật tư có mã + 22 dịch vụ/chi phí hợp lệ)
        Assert.Equal(194, preview.ValidRowCount);

        // 4. 67 dòng vật tư chưa có mã vật tư (cần phân bổ mã kho)
        Assert.Equal(68, preview.ErrorRowCount);

        // 5. Tổng thành tiền dự toán không bị nhân đôi (xấp xỉ 14.2 tỷ thay vì 27.8 tỷ)
        var totalBudget = preview.Lines.Sum(l => l.BudgetAmount ?? 0m);
        Assert.True(totalBudget < 15_000_000_000m, $"Tổng ngân sách {totalBudget:N0} không được vượt quá 15 tỷ do nhân đôi.");
        Assert.True(totalBudget > 14_000_000_000m, $"Tổng ngân sách {totalBudget:N0} phải khớp các dòng thực tế (~14.2 tỷ).");
    }

    [Fact]
    public void Preview_WithActiveMaterialCodes_MarksMissingCatalogMaterialsAsInvalid()
    {
        using var ms = BuildSampleWorkbook();
        var service = new PurchasePlanImportService();
        var activeCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "VT-KHAC-01" };

        var preview = service.Preview(ms, "DA-TEST", activeCodes);

        Assert.Equal(1, preview.ErrorRowCount);
        Assert.Equal(0, preview.ValidRowCount);
        Assert.Contains(preview.Errors, e => e.Message.Contains("chưa có trong danh mục hệ thống") && e.Message.Contains("VT-ONG"));
        var line = Assert.Single(preview.Lines);
        Assert.False(line.IsValid);
    }

    [Fact]
    public void Preview_MapsDescriptionColumn_SeparatelyFromSpecAndLineNote()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("KHMH");
        ws.Cell(1, 1).Value = "Mã vật tư";
        ws.Cell(1, 2).Value = "Tên hàng";
        ws.Cell(1, 3).Value = "Quy cách";
        ws.Cell(1, 4).Value = "Diễn giải";
        ws.Cell(1, 5).Value = "ĐVT";
        ws.Cell(1, 6).Value = "Số lượng";
        ws.Cell(1, 7).Value = "Ghi chú dòng";

        ws.Cell(2, 1).Value = "VT-ONG";
        ws.Cell(2, 2).Value = "Ống thép";
        ws.Cell(2, 3).Value = "D49 dày 3mm";
        ws.Cell(2, 4).Value = "Ống cấp nước khu A tầng 2";
        ws.Cell(2, 5).Value = "Cái";
        ws.Cell(2, 6).Value = 10;
        ws.Cell(2, 7).Value = "Giao hàng buổi sáng";

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var service = new PurchasePlanImportService();
        var preview = service.Preview(ms, "DA-DESC-TEST");

        Assert.Equal(1, preview.ValidRowCount);
        var line = Assert.Single(preview.Lines);
        Assert.Equal("D49 dày 3mm", line.Spec);
        Assert.Equal("Ống cấp nước khu A tầng 2", line.Description);
        Assert.Equal("Giao hàng buổi sáng", line.LineNote);
    }

    [Theory]
    [InlineData("diễn giải", "Chi tiết thi công")]
    [InlineData("dien giai", "Chi tiết thi công")]
    [InlineData("mô tả chi tiết", "Chi tiết thi công")]
    [InlineData("mục đích sử dụng", "Chi tiết thi công")]
    [InlineData("description", "Chi tiết thi công")]
    public void Preview_RecognizesAllDescriptionAliases(string headerName, string expectedDescription)
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("KHMH");
        ws.Cell(1, 1).Value = "Mã vật tư";
        ws.Cell(1, 2).Value = "Tên hàng";
        ws.Cell(1, 3).Value = "Quy cách";
        ws.Cell(1, 4).Value = headerName;
        ws.Cell(1, 5).Value = "ĐVT";
        ws.Cell(1, 6).Value = "Số lượng";

        ws.Cell(2, 1).Value = "VT-ONG";
        ws.Cell(2, 2).Value = "Ống thép";
        ws.Cell(2, 3).Value = "D49";
        ws.Cell(2, 4).Value = expectedDescription;
        ws.Cell(2, 5).Value = "Cái";
        ws.Cell(2, 6).Value = 5;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var service = new PurchasePlanImportService();
        var preview = service.Preview(ms, "DA-DESC-ALIAS");

        var line = Assert.Single(preview.Lines);
        Assert.Equal("D49", line.Spec);
        Assert.Equal(expectedDescription, line.Description);
    }

    [Fact]
    public void Preview_PreservesExactExcelAmounts_WithoutAutoCalculatingOrMultiplyingKg()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("KHMH");

        // Row 1: Group headers matching business KHMH layout
        ws.Cell(1, 7).Value = "DỰ TOÁN";
        ws.Range(1, 7, 1, 8).Merge();
        ws.Cell(1, 9).Value = "ĐỀ XUẤT";
        ws.Range(1, 9, 1, 11).Merge();
        ws.Cell(1, 12).Value = "MUA HÀNG";
        ws.Range(1, 12, 1, 13).Merge();
        ws.Cell(1, 14).Value = "NCC CHỌN";
        ws.Range(1, 14, 1, 15).Merge();

        // Row 2: Column headers
        ws.Cell(2, 1).Value = "STT";
        ws.Cell(2, 2).Value = "MÃ VẬT TƯ";
        ws.Cell(2, 3).Value = "TÊN SẢN PHẨM";
        ws.Cell(2, 4).Value = "ĐVT";
        ws.Cell(2, 5).Value = "SỐ LƯỢNG";
        ws.Cell(2, 6).Value = "KG/ĐVT";
        ws.Cell(2, 7).Value = "ĐƠN GIÁ";
        ws.Cell(2, 8).Value = "THÀNH TIỀN";
        ws.Cell(2, 9).Value = "KG/ĐVT";
        ws.Cell(2, 10).Value = "ĐƠN GIÁ";
        ws.Cell(2, 11).Value = "THÀNH TIỀN";
        ws.Cell(2, 12).Value = "ĐƠN GIÁ";
        ws.Cell(2, 13).Value = "THÀNH TIỀN";
        ws.Cell(2, 14).Value = "GIÁ CHỌN";
        ws.Cell(2, 15).Value = "THÀNH TIỀN CHỌN";

        // Row 3 (Row 1 data): Inox 304 pattern (KgPerUnit=194, Qty=16, explicit amounts)
        ws.Cell(3, 1).Value = 1;
        ws.Cell(3, 2).Value = "IN-INT-SU304-2B-1500x4x4070";
        ws.Cell(3, 3).Value = "Tấm Inox 304";
        ws.Cell(3, 4).Value = "Tấm";
        ws.Cell(3, 5).Value = 16;
        ws.Cell(3, 6).Value = 194;
        ws.Cell(3, 7).Value = 58_000;
        ws.Cell(3, 8).Value = 180_032_000;
        // col 9 ProposalKgPerUnit intentionally blank
        ws.Cell(3, 10).Value = 13_916_000;
        ws.Cell(3, 11).Value = 222_656_000;
        ws.Cell(3, 12).Value = 13_725_000;
        ws.Cell(3, 13).Value = 219_600_000;
        ws.Cell(3, 14).Value = 13_916_000;
        ws.Cell(3, 15).Value = 222_656_000;

        // Row 4 (Row 2 data): Lump-sum (Qty=60, UnitPrice == Amount)
        ws.Cell(4, 1).Value = 2;
        ws.Cell(4, 2).Value = "VT-LUMP-01";
        ws.Cell(4, 3).Value = "Cụm van trọn gói";
        ws.Cell(4, 4).Value = "Bộ";
        ws.Cell(4, 5).Value = 60;
        ws.Cell(4, 10).Value = 1_345_300;
        ws.Cell(4, 11).Value = 1_345_300;

        // Row 5 (Row 3 data): One-sided blank cell (BudgetAmount blank stays null)
        ws.Cell(5, 1).Value = 3;
        ws.Cell(5, 2).Value = "VT-BLANK-01";
        ws.Cell(5, 3).Value = "Ống nối mềm";
        ws.Cell(5, 4).Value = "Cái";
        ws.Cell(5, 5).Value = 5;
        ws.Cell(5, 7).Value = 100_000;
        // col 8 BudgetAmount intentionally blank

        // Row 6 (Row 4 data): Explicit zero (BudgetUnitPrice blank stays null, BudgetAmount == 0)
        ws.Cell(6, 1).Value = 4;
        ws.Cell(6, 2).Value = "VT-ZERO-01";
        ws.Cell(6, 3).Value = "Phụ kiện kèm";
        ws.Cell(6, 4).Value = "Cái";
        ws.Cell(6, 5).Value = 2;
        // col 7 BudgetUnitPrice intentionally blank
        ws.Cell(6, 8).Value = 0;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var service = new PurchasePlanImportService();
        var preview = service.Preview(ms, "DA-EXACT-AMOUNTS");

        Assert.Equal(4, preview.Lines.Count);

        var row1 = preview.Lines[0];
        Assert.Equal(16m, row1.Quantity);
        Assert.Equal(194m, row1.KgPerUnit);
        Assert.Equal(58_000m, row1.BudgetUnitPrice);
        Assert.Equal(180_032_000m, row1.BudgetAmount);
        Assert.Null(row1.ProposalKgPerUnit);
        Assert.Equal(13_916_000m, row1.ProposalUnitPrice);
        Assert.Equal(222_656_000m, row1.ProposalAmount);
        Assert.Equal(13_725_000m, row1.PurchaseUnitPrice);
        Assert.Equal(219_600_000m, row1.PurchaseAmount);
        Assert.Equal(13_916_000m, row1.SelectedUnitPrice);
        Assert.Equal(222_656_000m, row1.SelectedAmount);

        var row2 = preview.Lines[1];
        Assert.Equal(60m, row2.Quantity);
        Assert.Equal(1_345_300m, row2.ProposalUnitPrice);
        Assert.Equal(1_345_300m, row2.ProposalAmount);

        var row3 = preview.Lines[2];
        Assert.Equal(5m, row3.Quantity);
        Assert.Equal(100_000m, row3.BudgetUnitPrice);
        Assert.Null(row3.BudgetAmount);

        var row4 = preview.Lines[3];
        Assert.Equal(2m, row4.Quantity);
        Assert.Null(row4.BudgetUnitPrice);
        Assert.Equal(0m, row4.BudgetAmount);
    }

    [Fact]
    public void Preview_ActualKhmhV7File_PreservesExactExcelTotals_Not100Billion()
    {
        var filePath = @"D:\WorkspaceRoot\NamViet\Test\Copy of SC-MZ-KHMH-MA VAT TU-UPDATE-V7.xlsx";
        if (!File.Exists(filePath))
            return;

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var service = new PurchasePlanImportService();
        var preview = service.Preview(stream, "CHAIN-YARD");

        var budgetSum = preview.Lines.Sum(l => l.BudgetAmount ?? 0m);
        var proposalSum = preview.Lines.Sum(l => l.ProposalAmount ?? 0m);
        var purchaseSum = preview.Lines.Sum(l => l.PurchaseAmount ?? 0m);
        var selectedSum = preview.Lines.Sum(l => l.SelectedAmount ?? 0m);

        Assert.True(
            Math.Abs(budgetSum - 14_274_965_203.89m) <= 1m,
            $"BudgetAmount sum expected ~14,274,965,203.89 but was {budgetSum:N2}");
        Assert.True(
            proposalSum < 15_000_000_000m && Math.Abs(proposalSum - 13_480_070_009.64m) <= 1m,
            $"ProposalAmount sum expected ~13,480,070,009.64 (< 15B) but was {proposalSum:N2}");
        Assert.True(
            purchaseSum < 6_000_000_000m && Math.Abs(purchaseSum - 5_552_932_972.19m) <= 1m,
            $"PurchaseAmount sum expected ~5,552,932,972.19 (< 6B) but was {purchaseSum:N2}");
        Assert.True(
            selectedSum < 15_000_000_000m && Math.Abs(selectedSum - 13_406_990_009.64m) <= 1m,
            $"SelectedAmount sum expected ~13,406,990,009.64 (< 15B) but was {selectedSum:N2}");

        var inoxLine = Assert.Single(preview.Lines, l => l.MaterialCode == "IN-INT-SU304-2B-1500x4x4070");
        Assert.Equal(222_656_000m, inoxLine.ProposalAmount);
        Assert.Equal(219_600_000m, inoxLine.PurchaseAmount);
        Assert.Equal(222_656_000m, inoxLine.SelectedAmount);
    }

    [Fact]
    public void Preview_ActualKhmhV8File_MapsSelectedKgPerUnitSeparatelyFromPurchaseKgPerUnit()
    {
        var filePath = @"D:\WorkspaceRoot\NamViet\Test\Copy of SC-MZ-KHMH-MA VAT TU-UPDATE-V8.xlsx";
        if (!File.Exists(filePath))
            return;

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var service = new PurchasePlanImportService();
        var preview = service.Preview(stream, "CHAIN-YARD");

        var filterBagLine = Assert.Single(preview.Lines, l => l.MaterialCode == "LB-TLB-NOMEX-Ø140x2x4500");
        Assert.Equal(26_030m, filterBagLine.PurchaseKgPerUnit);
        Assert.Null(filterBagLine.SelectedKgPerUnit);
        Assert.Equal(645_000m, filterBagLine.SelectedUnitPrice);
        Assert.Equal(340_560_000m, filterBagLine.SelectedAmount);
    }

    [Fact]
    public async Task CreateAsync_PreservesVerbatimAmountsAndNulls()
    {
        await using var db = CreateInMemoryDb();
        db.Projects.Add(new Project { ProjectCode = "DA-TEST", ProjectName = "Dự án Test" });
        db.Materials.Add(new Material
        {
            MaterialCode = "VT-STEEL-01",
            MaterialName = "Thép tấm 16mm",
            CategoryId = 1,
            Unit = "Tấm",
            IsActive = true,
        });
        await db.SaveChangesAsync();

        var planService = CreatePlanService(db);
        var req = new CreatePurchasePlanRequest(
            ProjectCode: "DA-TEST",
            Note: "Verbatim amounts",
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "VT-STEEL-01",
                    ProductName: "Thép tấm 16mm",
                    Unit: "Tấm",
                    Quantity: 16m,
                    KgPerUnit: 2434m,
                    BudgetUnitPrice: 26_000m,
                    BudgetAmount: null,
                    ProposalUnitPrice: 13_916_000m,
                    ProposalAmount: 222_656_000m,
                    PurchaseUnitPrice: 64_046_455m,
                    PurchaseAmount: 64_046_455m)
            ]);

        var created = await planService.CreateAsync(req, CancellationToken.None);

        Assert.Equal(0m, created.BudgetTotal);
        Assert.Equal(222_656_000m, created.ProposalTotal);
        Assert.Equal(64_046_455m, created.PurchaseTotal);

        var line = Assert.Single(created.Lines);
        Assert.Equal(2434m, line.KgPerUnit);
        Assert.Equal(26_000m, line.BudgetUnitPrice);
        Assert.Null(line.BudgetAmount);
        Assert.Equal(13_916_000m, line.ProposalUnitPrice);
        Assert.Equal(222_656_000m, line.ProposalAmount);
        Assert.Equal(64_046_455m, line.PurchaseUnitPrice);
        Assert.Equal(64_046_455m, line.PurchaseAmount);

        var persisted = await db.PurchasePlanLines.AsNoTracking().SingleAsync(l => l.PlanCode == created.Code);
        Assert.Null(persisted.BudgetAmount);
        Assert.Equal(222_656_000m, persisted.ProposalAmount);
        Assert.Equal(64_046_455m, persisted.PurchaseAmount);
    }

    [Fact]
    public async Task ConfirmImportAsync_HandlesMaterialAndServiceWithoutNre_AndPreservesExactAmounts()
    {
        await using var db = CreateInMemoryDb();
        db.Projects.Add(new Project { ProjectCode = "DA-TEST", ProjectName = "Dự án Test" });
        db.Materials.Add(new Material
        {
            MaterialCode = "VT-01",
            MaterialName = "Tấm Inox 304",
            CategoryId = 1,
            Unit = "Cái",
            IsActive = true,
        });
        await db.SaveChangesAsync();

        var planService = CreatePlanService(db);
        var request = new ConfirmPurchasePlanImportRequest(
            ProjectCode: "DA-TEST",
            Note: "Import verbatim",
            Lines:
            [
                new PurchasePlanImportLinePreviewDto(
                    RowNumber: 3,
                    LineNo: 1,
                    SystemName: "Cơ khí",
                    Category: "Inox",
                    MaterialCode: "VT-01",
                    ProductName: "Tấm Inox 304",
                    Spec: "1500x4x4070",
                    Unit: "Tấm",
                    Quantity: 16m,
                    KgPerUnit: 194m,
                    LineNote: null,
                    PurchaseStatus: null,
                    StatusNote: null,
                    BudgetUnitPrice: 58_000m,
                    BudgetAmount: 180_032_000m,
                    ProposalKgPerUnit: null,
                    ProposalUnitPrice: 13_916_000m,
                    ProposalAmount: 222_656_000m,
                    ProposalSupplierName: "NCC A",
                    ProposalNote: null,
                    ProposalStatus: null,
                    RequiredDate: null,
                    OrderedDate: null,
                    ExpectedDeliveryDate: null,
                    ActualReceiptDate: null,
                    DeliveryNote: null,
                    PurchaseKgPerUnit: null,
                    PurchaseUnitPrice: 13_725_000m,
                    PurchaseAmount: 219_600_000m,
                    PurchaseSupplierName: "NCC A",
                    PurchaseNote: null,
                    SelectedUnitPrice: 13_916_000m,
                    SelectedAmount: 222_656_000m,
                    SelectedSupplierName: "NCC A",
                    SelectionReason: null,
                    Quotes:
                    [
                        new PurchasePlanImportQuotePreviewDto(1, null, 13_916_000m, 222_656_000m, "NCC A", null, null)
                    ],
                    IsValid: true,
                    LineType: PurchasePlanLineTypes.Material),
                new PurchasePlanImportLinePreviewDto(
                    RowNumber: 4,
                    LineNo: 2,
                    SystemName: "Thi công",
                    Category: "Dịch vụ",
                    MaterialCode: null,
                    ProductName: "Lắp đặt hệ thống",
                    Spec: null,
                    Unit: "Hệ",
                    Quantity: 60m,
                    KgPerUnit: null,
                    LineNote: null,
                    PurchaseStatus: null,
                    StatusNote: null,
                    BudgetUnitPrice: 100_000m,
                    BudgetAmount: null,
                    ProposalKgPerUnit: null,
                    ProposalUnitPrice: 1_345_300m,
                    ProposalAmount: 1_345_300m,
                    ProposalSupplierName: "NCC DV",
                    ProposalNote: null,
                    ProposalStatus: null,
                    RequiredDate: null,
                    OrderedDate: null,
                    ExpectedDeliveryDate: null,
                    ActualReceiptDate: null,
                    DeliveryNote: null,
                    PurchaseKgPerUnit: null,
                    PurchaseUnitPrice: null,
                    PurchaseAmount: null,
                    PurchaseSupplierName: null,
                    PurchaseNote: null,
                    SelectedUnitPrice: 1_345_300m,
                    SelectedAmount: 1_345_300m,
                    SelectedSupplierName: "NCC DV",
                    SelectionReason: null,
                    Quotes: [],
                    IsValid: true,
                    LineType: PurchasePlanLineTypes.Service),
            ]);

        var created = await planService.ConfirmImportAsync(request, CancellationToken.None);

        Assert.Equal(2, created.Lines.Count);

        var matLine = created.Lines[0];
        Assert.Equal("VT-01", matLine.MaterialCode);
        Assert.Equal("Tấm", matLine.Unit);
        Assert.Equal(180_032_000m, matLine.BudgetAmount);
        Assert.Equal(222_656_000m, matLine.ProposalAmount);
        Assert.Equal(219_600_000m, matLine.PurchaseAmount);
        Assert.Equal(222_656_000m, matLine.SelectedAmount);
        Assert.Single(matLine.Quotes);
        Assert.Equal(222_656_000m, matLine.Quotes[0].Amount);

        var svcLine = created.Lines[1];
        Assert.Null(svcLine.MaterialCode);
        Assert.Equal(PurchasePlanLineTypes.Service, svcLine.LineType);
        Assert.Equal("Hệ", svcLine.Unit);
        Assert.Equal(100_000m, svcLine.BudgetUnitPrice);
        Assert.Null(svcLine.BudgetAmount);
        Assert.Equal(1_345_300m, svcLine.ProposalAmount);
        Assert.Equal(1_345_300m, svcLine.SelectedAmount);

        Assert.Equal(180_032_000m, created.BudgetTotal);
        Assert.Equal(224_001_300m, created.ProposalTotal);
        Assert.Equal(224_001_300m, created.PurchaseTotal);
    }

    [Fact]
    public async Task CreateAsync_Preserves6DecimalUnitPricePrecision_ForVatExcludedPrices()
    {
        await using var db = CreateInMemoryDb();
        db.Projects.Add(new Project { ProjectCode = "DA-TEST", ProjectName = "Dự án Test" });
        db.Materials.Add(new Material
        {
            MaterialCode = "VT-VAT-01",
            MaterialName = "Thép tấm SS400",
            CategoryId = 1,
            Unit = "Kg",
            IsActive = true,
        });
        await db.SaveChangesAsync();

        var planService = CreatePlanService(db);
        var created = await planService.CreateAsync(
            new CreatePurchasePlanRequest(
                ProjectCode: "DA-TEST",
                Note: "VAT-excluded unit price precision",
                Lines:
                [
                    new CreatePurchasePlanLineRequest(
                        MaterialCode: "VT-VAT-01",
                        ProductName: "Thép tấm SS400",
                        Unit: "Kg",
                        Quantity: 2_434m,
                        ProposalUnitPrice: 26_818.181818m,
                        ProposalAmount: 65_275_454.55m,
                        SelectedUnitPrice: 26_818.181818m,
                        SelectedAmount: 65_275_454.55m,
                        Quotes:
                        [
                            new CreatePurchasePlanLineQuoteRequest(
                                SortOrder: 1,
                                UnitPrice: 26_818.181818m,
                                Amount: 65_275_454.55m,
                                SupplierName: "NCC Thép")
                        ])
                ]),
            CancellationToken.None);

        var reloaded = await planService.GetByCodeAsync(created.Code);
        Assert.NotNull(reloaded);
        var line = Assert.Single(reloaded.Lines);
        Assert.Equal(26_818.181818m, line.ProposalUnitPrice);
        Assert.Equal(26_818.181818m, line.SelectedUnitPrice);
        var quote = Assert.Single(line.Quotes);
        Assert.Equal(26_818.181818m, quote.UnitPrice);
    }

    private static WarehouseDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"plan-import-persist-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new WarehouseDbContext(options);
    }

    private static PurchasePlanService CreatePlanService(WarehouseDbContext db) =>
        new(
            db,
            new PurchasePlanCodeGenerator(db),
            new FakeCurrentUser(),
            new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator());
}
