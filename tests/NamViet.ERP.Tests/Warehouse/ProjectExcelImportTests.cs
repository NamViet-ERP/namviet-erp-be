using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Drawing.Spreadsheet;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Tests.Warehouse;

public class ProjectExcelImportTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ProjectImportExcelService _service;
    private readonly ProjectsController _controller;

    public ProjectExcelImportTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"project-excel-import-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        _db = new WarehouseDbContext(options);
        _service = new ProjectImportExcelService(_db);
        _controller = new ProjectsController(
            _db,
            null!,
            new ProjectBudgetService(_db),
            new CreateProjectValidator(),
            new InlineValidator<UpdateProjectRequest>());
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void BuildExcelTemplate_GeneratesValidWorkbookWithExpectedSheetsHeadersAndSamples()
    {
        var bytes = _service.BuildExcelTemplate();
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        using var ms = new MemoryStream(bytes);
        using var workbook = new XLWorkbook(ms);

        var dataSheet = workbook.Worksheet("Du an");
        Assert.NotNull(dataSheet);
        Assert.Equal("Mã dự án (*)", dataSheet.Cell(1, 1).GetString());
        Assert.Equal("Tên dự án (*)", dataSheet.Cell(1, 2).GetString());
        Assert.Equal("Khách hàng", dataSheet.Cell(1, 3).GetString());
        Assert.Equal("Giai đoạn", dataSheet.Cell(1, 4).GetString());
        Assert.Equal("PM / Chỉ huy trưởng", dataSheet.Cell(1, 5).GetString());
        Assert.Equal("Ngày bắt đầu (dd/MM/yyyy)", dataSheet.Cell(1, 6).GetString());
        Assert.Equal("Ngày kết thúc (dd/MM/yyyy)", dataSheet.Cell(1, 7).GetString());
        Assert.Equal("Ngân sách vật tư", dataSheet.Cell(1, 8).GetString());
        Assert.Equal("Ghi chú", dataSheet.Cell(1, 9).GetString());

        Assert.Equal("26-VINAFOOD-TS-5T-12TH", dataSheet.Cell(2, 1).GetString());
        Assert.Equal("26-WOODLANDS-TS-25T-24TH", dataSheet.Cell(3, 1).GetString());

        var guideSheet = workbook.Worksheet("Huong dan");
        Assert.NotNull(guideSheet);
        Assert.Contains("HƯỚNG DẪN", guideSheet.Cell(1, 1).GetString());
    }

    [Fact]
    public async Task PreviewAndImport_RealGoogleSheetLayout_AutoSelectsSheetSkipsSubHeaderAndCreatesWarehouses()
    {
        using var ms = CreateGoogleSheetStyleWorkbook();

        var preview = await _service.PreviewExcelAsync(ms, null, CancellationToken.None);

        Assert.Equal(3, preview.AvailableSheets.Count);
        Assert.Equal("📋 Thông tin dự án", preview.SelectedSheet);
        Assert.Equal(2, preview.TotalRows);
        Assert.Equal(2, preview.ValidRows);
        Assert.Equal(0, preview.ErrorRows);

        var r1 = preview.Rows[0];
        Assert.Equal("26-VINAFOOD-TS-5T-12TH", r1.ProjectCode);
        Assert.Equal("26-VINAFOOD-TS-5T-12TH", r1.ProjectName);
        Assert.Equal("Công ty Lương thực Vinafood", r1.ClientName);
        Assert.Equal("Đang thi công", r1.Stage);
        Assert.Equal("Nguyễn Văn An", r1.PmName);
        Assert.Equal("2026-02-15", r1.StartDate);
        Assert.Equal(1m, r1.MaterialBudget);
        Assert.Contains("Tầng sôi", r1.Note);
        Assert.True(r1.IsValid);
        Assert.False(r1.IsExisting);

        // Row 2 has system role account "Kho hàng" -> cleared, and empty date -> inferred 2026-01-01
        var r2 = preview.Rows[1];
        Assert.Equal("26-WOODLANDS-TS-25T-24TH", r2.ProjectCode);
        Assert.Null(r2.PmName);
        Assert.Equal("2026-01-01", r2.StartDate);
        Assert.True(r2.IsValid);

        ms.Position = 0;
        var importResult = await _service.ImportExcelAsync(ms, null, overwriteExisting: false, CancellationToken.None);
        Assert.Equal(2, importResult.ImportedCount);
        Assert.Equal(0, importResult.UpdatedCount);
        Assert.Equal(0, importResult.SkippedCount);
        Assert.Empty(importResult.Errors);

        var projects = await _db.Projects.ToListAsync();
        Assert.Equal(2, projects.Count);
        Assert.All(projects, p =>
        {
            Assert.Equal(ProjectType.Project, p.ProjectType);
            Assert.Equal(ProjectStatus.Active, p.Status);
            Assert.Equal(Guid.Empty, p.PmId);
        });

        var warehouses = await _db.WmsWarehouses.ToListAsync();
        Assert.Equal(2, warehouses.Count);
        Assert.Contains(warehouses, w => w.Id == "26-VINAFOOD-TS-5T-12TH" && w.Group == "Kho dự án" && w.Status == "active");
        Assert.Contains(warehouses, w => w.Id == "26-WOODLANDS-TS-25T-24TH" && w.Group == "Kho dự án" && w.Status == "active");
    }

    [Fact]
    public async Task PreviewAndImport_StandardTemplate_DetectsDuplicatesAndRespectsOverwriteExisting()
    {
        // Seed an existing project + warehouse
        _db.Projects.Add(new Project
        {
            ProjectCode = "26-VINAFOOD-TS-5T-12TH",
            ProjectName = "Old Name",
            ClientName = "Old Client",
            Stage = "Chuẩn bị",
            PmName = "Old PM",
            StartDate = new DateOnly(2026, 1, 1),
            MaterialBudget = 500_000_000m,
            Status = ProjectStatus.Active,
        });
        _db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = "26-VINAFOOD-TS-5T-12TH",
            Code = "26-VINAFOOD-TS-5T-12TH",
            Name = "Old Name",
            Group = "Kho dự án",
            Status = "active",
        });
        await _db.SaveChangesAsync();

        var templateBytes = _service.BuildExcelTemplate();
        using var ms = new MemoryStream(templateBytes);

        // Preview should detect 26-VINAFOOD-TS-5T-12TH as IsExisting
        var preview = await _service.PreviewExcelAsync(ms, null, CancellationToken.None);
        Assert.Equal("Du an", preview.SelectedSheet);
        Assert.Equal(3, preview.TotalRows);
        Assert.Equal(3, preview.ValidRows);
        Assert.Equal(1, preview.ExistingRows);
        Assert.True(preview.Rows[0].IsExisting);
        Assert.False(preview.Rows[1].IsExisting);

        // Import with overwriteExisting = false -> skips existing, imports 2 new
        ms.Position = 0;
        var skipResult = await _service.ImportExcelAsync(ms, null, overwriteExisting: false, CancellationToken.None);
        Assert.Equal(2, skipResult.ImportedCount);
        Assert.Equal(0, skipResult.UpdatedCount);
        Assert.Equal(1, skipResult.SkippedCount);

        var unchanged = await _db.Projects.FirstAsync(p => p.ProjectCode == "26-VINAFOOD-TS-5T-12TH");
        Assert.Equal("Old Name", unchanged.ProjectName);

        // Import with overwriteExisting = true -> updates all 3
        ms.Position = 0;
        var overwriteResult = await _service.ImportExcelAsync(ms, null, overwriteExisting: true, CancellationToken.None);
        Assert.Equal(0, overwriteResult.ImportedCount);
        Assert.Equal(3, overwriteResult.UpdatedCount);
        Assert.Equal(0, overwriteResult.SkippedCount);

        var updated = await _db.Projects.FirstAsync(p => p.ProjectCode == "26-VINAFOOD-TS-5T-12TH");
        Assert.Equal("Lò hơi tầng sôi 5T - Vinafood", updated.ProjectName);
        Assert.Equal("Đang thi công", updated.Stage);
        Assert.Equal(1_500_000_000m, updated.MaterialBudget);
    }

    [Fact]
    public async Task PreviewExcel_DuplicateProjectCodesInFile_MarksDuplicateRowInvalid()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Du an");
        sheet.Cell(1, 1).Value = "Mã dự án (*)";
        sheet.Cell(1, 2).Value = "Tên dự án (*)";

        sheet.Cell(2, 1).Value = "DA-2026-010";
        sheet.Cell(2, 2).Value = "Dự án A";

        sheet.Cell(3, 1).Value = "da-2026-010";
        sheet.Cell(3, 2).Value = "Dự án A trùng";

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        ms.Position = 0;

        var preview = await _service.PreviewExcelAsync(ms, null, CancellationToken.None);

        Assert.Equal(2, preview.TotalRows);
        Assert.Equal(1, preview.ValidRows);
        Assert.Equal(1, preview.ErrorRows);
        Assert.True(preview.Rows[0].IsValid);
        Assert.False(preview.Rows[1].IsValid);
        Assert.Contains("trùng lặp", preview.Rows[1].Error);
    }

    [Fact]
    public async Task ControllerEndpoints_TemplatePreviewAndImport_ReturnExpectedResults()
    {
        var templateResult = _controller.DownloadExcelTemplate(_service);
        var fileResult = Assert.IsType<FileContentResult>(templateResult);
        Assert.Equal("Mau_Nhap_DuAn.xlsx", fileResult.FileDownloadName);
        Assert.NotEmpty(fileResult.FileContents);

        using var ms = new MemoryStream(fileResult.FileContents);
        IFormFile formFile = new FormFile(ms, 0, ms.Length, "file", "Mau_Nhap_DuAn.xlsx");

        var previewAction = await _controller.PreviewExcel(_service, formFile, null, CancellationToken.None);
        var previewOk = Assert.IsType<OkObjectResult>(previewAction.Result);
        var previewDto = Assert.IsType<ProjectImportPreviewResponseDto>(previewOk.Value);
        Assert.Equal(3, previewDto.ValidRows);

        ms.Position = 0;
        var importAction = await _controller.ImportExcel(_service, formFile, null, false, CancellationToken.None);
        var importOk = Assert.IsType<OkObjectResult>(importAction.Result);
        var importDto = Assert.IsType<ProjectImportResultDto>(importOk.Value);
        Assert.Equal(3, importDto.ImportedCount);
    }

    [Fact]
    public async Task PreviewAndImport_WorkbookWithDuplicatePictureIds_StripsDrawingsAndParsesSuccessfully()
    {
        var templateBytes = _service.BuildExcelTemplate();
        using var ms = new MemoryStream();
        ms.Write(templateBytes, 0, templateBytes.Length);
        ms.Position = 0;

        // Inject a DrawingsPart with two pictures sharing Id = 0 (mimicking Google Sheets export)
        using (var doc = SpreadsheetDocument.Open(ms, true))
        {
            var wsPart = doc.WorkbookPart!.WorksheetParts.First();
            var drawingsPart = wsPart.AddNewPart<DrawingsPart>();
            var relId = wsPart.GetIdOfPart(drawingsPart);

            drawingsPart.WorksheetDrawing = new WorksheetDrawing(
                new TwoCellAnchor(
                    new DocumentFormat.OpenXml.Drawing.Spreadsheet.FromMarker(
                        new ColumnId("0"), new ColumnOffset("0"), new RowId("0"), new RowOffset("0")),
                    new DocumentFormat.OpenXml.Drawing.Spreadsheet.ToMarker(
                        new ColumnId("1"), new ColumnOffset("0"), new RowId("1"), new RowOffset("0")),
                    new DocumentFormat.OpenXml.Drawing.Spreadsheet.Picture(
                        new NonVisualPictureProperties(
                            new NonVisualDrawingProperties { Id = 0U, Name = "Pic1" },
                            new NonVisualPictureDrawingProperties()),
                        new BlipFill(),
                        new ShapeProperties()),
                    new ClientData()),
                new TwoCellAnchor(
                    new DocumentFormat.OpenXml.Drawing.Spreadsheet.FromMarker(
                        new ColumnId("1"), new ColumnOffset("0"), new RowId("0"), new RowOffset("0")),
                    new DocumentFormat.OpenXml.Drawing.Spreadsheet.ToMarker(
                        new ColumnId("2"), new ColumnOffset("0"), new RowId("1"), new RowOffset("0")),
                    new DocumentFormat.OpenXml.Drawing.Spreadsheet.Picture(
                        new NonVisualPictureProperties(
                            new NonVisualDrawingProperties { Id = 0U, Name = "Pic2" },
                            new NonVisualPictureDrawingProperties()),
                        new BlipFill(),
                        new ShapeProperties()),
                    new ClientData()));
            drawingsPart.WorksheetDrawing.Save();

            wsPart.Worksheet.AppendChild(new Drawing { Id = relId });
            wsPart.Worksheet.Save();
            doc.Save();
        }

        ms.Position = 0;
        var preview = await _service.PreviewExcelAsync(ms, null, CancellationToken.None);

        Assert.Equal("Du an", preview.SelectedSheet);
        Assert.Equal(3, preview.TotalRows);
        Assert.Equal(3, preview.ValidRows);
        Assert.Equal(0, preview.ErrorRows);

        ms.Position = 0;
        var import = await _service.ImportExcelAsync(ms, null, overwriteExisting: false, CancellationToken.None);
        Assert.Equal(3, import.ImportedCount);
    }

    [Fact]
    public async Task PreviewExcel_TrailingTemplateRowsWithCheckboxesOrStt_AreSkippedCleanly()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Du an");
        sheet.Cell(1, 1).Value = "STT";
        sheet.Cell(1, 2).Value = "Mã dự án (*)";
        sheet.Cell(1, 3).Value = "Tên dự án (*)";
        sheet.Cell(1, 4).Value = "Hoàn tất";

        sheet.Cell(2, 1).Value = 1;
        sheet.Cell(2, 2).Value = "26-VINAFOOD-TS-5T-12TH";
        sheet.Cell(2, 3).Value = "Dự án Vinafood";
        sheet.Cell(2, 4).Value = false;

        // Trailing template row with STT and checkbox FALSE, no project data
        sheet.Cell(3, 1).Value = 2;
        sheet.Cell(3, 4).Value = false;

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        ms.Position = 0;

        var preview = await _service.PreviewExcelAsync(ms, null, CancellationToken.None);

        Assert.Equal(1, preview.TotalRows);
        Assert.Equal(1, preview.ValidRows);
        Assert.Equal(0, preview.ErrorRows);
        Assert.Equal("26-VINAFOOD-TS-5T-12TH", preview.Rows[0].ProjectCode);
    }

    private static MemoryStream CreateGoogleSheetStyleWorkbook()
    {
        using var workbook = new XLWorkbook();

        // Sheet 1: Bản sao (should be deprioritized vs real sheet)
        var copySheet = workbook.Worksheets.Add("Bản sao Thông tin dự án");
        copySheet.Cell(4, 1).Value = "📦 Tên/ mã dự án";
        copySheet.Cell(4, 2).Value = "TÊN KH";

        // Sheet 2: Real Google Sheet structure (Row 4 headers, Row 5 subheaders, Row 6+ data)
        var sheet = workbook.Worksheets.Add("📋 Thông tin dự án");
        sheet.Cell(1, 1).Value = "BẢNG THEO DÕI DỰ ÁN MAYZER";

        // Row 4 headers
        sheet.Cell(4, 1).Value = "📦 Tên/ mã dự án";
        sheet.Cell(4, 2).Value = "Giai đoạn ";
        sheet.Cell(4, 3).Value = "TÊN KH";
        sheet.Cell(4, 4).Value = "Ngày kí  HĐ";
        sheet.Cell(4, 5).Value = "💼 Sale phụ trách";
        sheet.Cell(4, 6).Value = "Loại lò";
        sheet.Cell(4, 7).Value = "Công suất";
        sheet.Cell(4, 8).Value = "Địa điểm thi công";

        // Row 5 subheader (empty ProjectCode, contains Dự kiến / Thực tế)
        sheet.Cell(5, 4).Value = "Đợt 1";
        sheet.Cell(5, 6).Value = "Dự kiến";
        sheet.Cell(5, 7).Value = "Thực tế";

        // Row 6 data
        sheet.Cell(6, 1).Value = "26-VINAFOOD-TS-5T-12TH";
        sheet.Cell(6, 2).Value = " Đang thi công ";
        sheet.Cell(6, 3).Value = "Công ty Lương thực Vinafood";
        sheet.Cell(6, 4).Value = new DateTime(2026, 2, 15);
        sheet.Cell(6, 5).Value = "Nguyễn Văn An";
        sheet.Cell(6, 6).Value = "Tầng sôi";
        sheet.Cell(6, 7).Value = "5 Tấn/h";
        sheet.Cell(6, 8).Value = "TP.HCM";

        // Row 7 data (system role account + empty date)
        sheet.Cell(7, 1).Value = "26-WOODLANDS-TS-25T-24TH";
        sheet.Cell(7, 2).Value = "Chuẩn bị";
        sheet.Cell(7, 3).Value = "Woodlands Việt Nam";
        sheet.Cell(7, 5).Value = "Kho hàng";

        // Sheet 3: Other sheet
        workbook.Worksheets.Add("Tổng hợp");

        var ms = new MemoryStream();
        workbook.SaveAs(ms);
        ms.Position = 0;
        return ms;
    }
}
