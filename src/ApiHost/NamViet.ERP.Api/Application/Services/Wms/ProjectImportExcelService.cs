using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Hr.Domain.Entities;
using NamViet.ERP.Modules.Hr.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IProjectImportExcelService
{
    byte[] BuildExcelTemplate();

    Task<ProjectImportPreviewResponseDto> PreviewExcelAsync(
        Stream stream,
        string? sheetName = null,
        CancellationToken ct = default);

    Task<ProjectImportResultDto> ImportExcelAsync(
        Stream stream,
        string? sheetName = null,
        bool overwriteExisting = false,
        CancellationToken ct = default);
}

public sealed class ProjectImportExcelService(
    WarehouseDbContext db,
    UserManager<ApplicationUser>? userManager = null,
    HrDbContext? hrDb = null) : IProjectImportExcelService
{
    private const int MaxDataRows = 2000;
    private const long MaxFileBytes = 5 * 1024 * 1024; // 5MB
    private const int MaxProjectCodeLength = 50;
    private const int MaxProjectNameLength = 255;

    private static readonly string[] TemplateHeaders =
    [
        "Mã dự án (*)",
        "Tên dự án (*)",
        "Khách hàng",
        "Giai đoạn",
        "PM / Chỉ huy trưởng",
        "Ngày bắt đầu (dd/MM/yyyy)",
        "Ngày kết thúc (dd/MM/yyyy)",
        "Ngân sách vật tư",
        "Ghi chú",
    ];

    private static readonly string[] DateFormats =
    [
        "dd/MM/yyyy",
        "d/M/yyyy",
        "dd-MM-yyyy",
        "d-M-yyyy",
        "yyyy-MM-dd",
        "yyyy/MM/dd",
        "dd.MM.yyyy",
    ];

    public byte[] BuildExcelTemplate()
    {
        using var workbook = new XLWorkbook();

        // ── Sheet 1: Danh mục dự án mẫu ───────────────────────────────────────
        var sheet = workbook.Worksheets.Add("Du an");

        for (var col = 0; col < TemplateHeaders.Length; col++)
        {
            var cell = sheet.Cell(1, col + 1);
            cell.Value = TemplateHeaders[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F4E79");
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        }

        var sampleRows = new (
            string Code,
            string Name,
            string Client,
            string Stage,
            string Pm,
            string Start,
            string End,
            decimal Budget,
            string Note)[]
        {
            ("26-VINAFOOD-TS-5T-12TH", "Lò hơi tầng sôi 5T - Vinafood", "Công ty CP Lương thực Vinafood", "Đang thi công", "Nguyễn Văn An", "15/01/2026", "30/06/2026", 1_500_000_000m, "Lò hơi tầng sôi 5 tấn/h - KCN Tân Bình"),
            ("26-WOODLANDS-TS-25T-24TH", "Hệ thống lò hơi 25T - Woodlands", "Công ty TNHH Woodlands Việt Nam", "Chuẩn bị", "Trần Minh Tuấn", "01/03/2026", "", 4_200_000_000m, "Lò hơi tầng sôi 25 tấn/h - Bình Dương"),
            ("26-MEKO-GH-10T-12TH", "Lò ghi xích 10T - Meko", "Nhà máy chế biến thủy sản Meko", "Nghiệm thu", "Lê Hoàng Nam", "10/02/2026", "15/08/2026", 2_350_000_000m, "Cần Thơ"),
        };

        for (var i = 0; i < sampleRows.Length; i++)
        {
            var r = sampleRows[i];
            var rowIdx = i + 2;
            sheet.Cell(rowIdx, 1).Value = r.Code;
            sheet.Cell(rowIdx, 2).Value = r.Name;
            sheet.Cell(rowIdx, 3).Value = r.Client;
            sheet.Cell(rowIdx, 4).Value = r.Stage;
            sheet.Cell(rowIdx, 5).Value = r.Pm;
            sheet.Cell(rowIdx, 6).Value = r.Start;
            sheet.Cell(rowIdx, 7).Value = r.End;
            sheet.Cell(rowIdx, 8).Value = r.Budget;
            sheet.Cell(rowIdx, 8).Style.NumberFormat.Format = "#,##0";
            sheet.Cell(rowIdx, 9).Value = r.Note;
        }

        sheet.Columns().AdjustToContents(14.0, 48.0);
        sheet.SheetView.FreezeRows(1);

        // ── Sheet 2: Hướng dẫn nhập liệu ──────────────────────────────────────
        var guideSheet = workbook.Worksheets.Add("Huong dan");
        guideSheet.Cell(1, 1).Value = "HƯỚNG DẪN NHẬP DỮ LIỆU DỰ ÁN (PROJECTS)";
        guideSheet.Cell(1, 1).Style.Font.Bold = true;
        guideSheet.Cell(1, 1).Style.Font.FontSize = 13;

        guideSheet.Cell(3, 1).Value = "1. Cột bắt buộc: Mã dự án (*) (tối đa 50 ký tự, không trùng lặp).";
        guideSheet.Cell(4, 1).Value = "2. Tên dự án (*): Tối đa 255 ký tự. Nếu để trống khi import từ bảng theo dõi tổng hợp, hệ thống sẽ tự lấy theo Mã dự án.";
        guideSheet.Cell(5, 1).Value = "3. Khách hàng, Giai đoạn, PM / Chỉ huy trưởng: Hệ thống tự chuẩn hóa khoảng trắng và loại bỏ tên tài khoản vai trò hệ thống.";
        guideSheet.Cell(6, 1).Value = "4. Ngày bắt đầu / Ngày kết thúc: Định dạng dd/MM/yyyy hoặc ngày Excel. Nếu để trống ngày bắt đầu, hệ thống tự suy luận từ tiền tố năm (vd: 26- -> 01/01/2026) hoặc ngày hiện tại.";
        guideSheet.Cell(7, 1).Value = "5. Ngân sách vật tư: Số dương (VNĐ). Nếu để trống hoặc bằng 0, hệ thống mặc định 1 đ.";
        guideSheet.Cell(8, 1).Value = "6. Hệ thống hỗ trợ cả file mẫu ERP chuẩn và file Google Sheet quản lý dự án (tự nhận diện sheet 'Thông tin dự án' và dòng tiêu đề).";
        guideSheet.Cell(9, 1).Value = "7. Khi import dự án mới, hệ thống tự động tạo Kho dự án tương ứng trong danh mục kho.";

        guideSheet.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<ProjectImportPreviewResponseDto> PreviewExcelAsync(
        Stream stream,
        string? sheetName = null,
        CancellationToken ct = default)
    {
        var parsed = await ParseWorkbookAsync(stream, sheetName, ct);
        return parsed.Preview;
    }

    public async Task<ProjectImportResultDto> ImportExcelAsync(
        Stream stream,
        string? sheetName = null,
        bool overwriteExisting = false,
        CancellationToken ct = default)
    {
        var parsed = await ParseWorkbookAsync(stream, sheetName, ct);
        var validRows = parsed.Rows.Where(r => r.Preview.IsValid).ToList();
        if (validRows.Count == 0)
        {
            return new ProjectImportResultDto(0, 0, 0, ["Không có dòng dữ liệu hợp lệ nào để import."]);
        }

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        try
        {
            var pmLookup = await BuildPmLookupAsync(ct);

            var codes = validRows
                .Select(r => r.Preview.ProjectCode)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var existingProjectsList = await db.Projects
                .IgnoreQueryFilters()
                .Where(p => codes.Contains(p.ProjectCode))
                .ToListAsync(ct);
            var existingProjects = existingProjectsList
                .ToDictionary(p => p.ProjectCode, StringComparer.OrdinalIgnoreCase);

            var existingWarehousesList = await db.WmsWarehouses
                .IgnoreQueryFilters()
                .Where(w => codes.Contains(w.Id) || codes.Contains(w.Code))
                .ToListAsync(ct);

            var importedCount = 0;
            var updatedCount = 0;
            var skippedCount = 0;
            var errors = new List<string>();
            var now = DateTime.UtcNow;

            foreach (var row in validRows)
            {
                var dto = row.Preview;
                var pmName = string.IsNullOrWhiteSpace(dto.PmName) ? string.Empty : dto.PmName.Trim();
                var pmId = !string.IsNullOrEmpty(pmName) && pmLookup.TryGetValue(pmName, out var foundPmId)
                    ? foundPmId
                    : Guid.Empty;

                if (existingProjects.TryGetValue(dto.ProjectCode, out var existingProject))
                {
                    if (!overwriteExisting)
                    {
                        skippedCount++;
                        continue;
                    }

                    if (existingProject.DeletedAt != null)
                    {
                        existingProject.DeletedAt = null;
                        existingProject.Status = ProjectStatus.Active;
                    }

                    existingProject.ProjectName = dto.ProjectName;
                    existingProject.ClientName = NormalizeOptional(dto.ClientName);
                    existingProject.Stage = NormalizeOptional(dto.Stage);
                    existingProject.PmName = pmName;
                    if (pmId != Guid.Empty)
                    {
                        existingProject.PmId = pmId;
                    }
                    existingProject.StartDate = row.StartDate;
                    existingProject.EndDate = row.EndDate;
                    if (dto.MaterialBudget > 1m)
                    {
                        existingProject.MaterialBudget = dto.MaterialBudget;
                    }
                    existingProject.UpdatedAt = now;

                    EnsureProjectWarehouse(existingWarehousesList, dto.ProjectCode, dto.ProjectName, now);
                    updatedCount++;
                }
                else
                {
                    var project = new Project
                    {
                        ProjectCode = dto.ProjectCode,
                        ProjectName = dto.ProjectName,
                        ProjectType = ProjectType.Project,
                        PmId = pmId,
                        PmName = pmName,
                        StartDate = row.StartDate,
                        EndDate = row.EndDate,
                        MaterialBudget = dto.MaterialBudget,
                        Status = ProjectStatus.Active,
                        ClientName = NormalizeOptional(dto.ClientName),
                        Stage = NormalizeOptional(dto.Stage),
                        CreatedAt = now,
                        UpdatedAt = now,
                    };

                    db.Projects.Add(project);
                    existingProjects[dto.ProjectCode] = project;
                    EnsureProjectWarehouse(existingWarehousesList, dto.ProjectCode, dto.ProjectName, now);
                    importedCount++;
                }
            }

            await db.SaveChangesAsync(ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }

            return new ProjectImportResultDto(importedCount, updatedCount, skippedCount, errors);
        }
        catch (Exception ex) when (ex is not DomainRuleException)
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(ct);
            }
            throw new DomainRuleException($"Lỗi trong quá trình import dự án: {ex.Message}");
        }
    }

    #region Parsing & Validation

    private sealed record RawCell(string Text, DateTime? DateValue, decimal? NumberValue);

    private sealed record RawExcelRow(int RowNumber, RawCell[] Cells);

    private sealed record ColumnMap(
        int ProjectCode,
        int ProjectName,
        int ClientName,
        int Stage,
        int PmName,
        int StartDate,
        int DepositDateFallback,
        int EndDate,
        int MaterialBudget,
        int Note,
        int Location,
        int BoilerType,
        int Capacity);

    private sealed record ParsedRowInternal(
        ProjectImportRowPreviewDto Preview,
        DateOnly StartDate,
        DateOnly? EndDate);

    private sealed record ParsedWorkbookResult(
        ProjectImportPreviewResponseDto Preview,
        List<ParsedRowInternal> Rows);

    private async Task<ParsedWorkbookResult> ParseWorkbookAsync(
        Stream stream,
        string? sheetName,
        CancellationToken ct)
    {
        using var workbook = OpenWorkbookSafe(stream);
        var availableSheets = workbook.Worksheets.Select(w => w.Name).ToList();
        if (availableSheets.Count == 0)
            throw new DomainRuleException("File Excel không có sheet nào.");

        var (selectedSheet, rawRows, headerIndex, colMap) = SelectSheetAndHeader(workbook, sheetName);

        if (headerIndex < 0 || colMap is null)
            throw new DomainRuleException(
                "Không tìm thấy dòng tiêu đề hợp lệ chứa cột Mã dự án (ví dụ: 'Mã dự án (*)' hoặc 'Tên/ mã dự án').");

        var existingProjectCodes = await db.Projects
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Select(p => p.ProjectCode)
            .ToListAsync(ct);

        var existingWarehouseIds = await db.WmsWarehouses
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Select(w => new { w.Id, w.Code })
            .ToListAsync(ct);

        var existingSet = new HashSet<string>(existingProjectCodes, StringComparer.OrdinalIgnoreCase);
        foreach (var w in existingWarehouseIds)
        {
            if (!string.IsNullOrWhiteSpace(w.Id)) existingSet.Add(w.Id);
            if (!string.IsNullOrWhiteSpace(w.Code)) existingSet.Add(w.Code);
        }

        var seenCodesInFile = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var parsedRows = new List<ParsedRowInternal>();
        var today = VietnamClock.Today;

        foreach (var rawRow in rawRows.Skip(headerIndex + 1))
        {
            if (parsedRows.Count >= MaxDataRows)
                break;

            var cells = rawRow.Cells;
            if (IsEmptyRow(cells) || IsSubHeaderRow(cells, colMap))
                continue;

            var projectCode = GetText(cells, colMap.ProjectCode).Trim();
            var rawProjectName = GetText(cells, colMap.ProjectName).Trim();
            var clientName = NormalizeOptional(GetText(cells, colMap.ClientName));
            var stage = NormalizeOptional(GetText(cells, colMap.Stage));
            var rawPmName = GetText(cells, colMap.PmName).Trim();

            // Skip trailing/template rows that only contain checkboxes, STT, or formatting without any project data
            if (string.IsNullOrWhiteSpace(projectCode)
                && string.IsNullOrWhiteSpace(rawProjectName)
                && clientName is null
                && stage is null
                && string.IsNullOrWhiteSpace(rawPmName))
            {
                continue;
            }

            var rowErrors = new List<string>();
            if (string.IsNullOrWhiteSpace(projectCode))
            {
                rowErrors.Add("Mã dự án không được để trống.");
            }
            else
            {
                if (projectCode.Length > MaxProjectCodeLength)
                    rowErrors.Add($"Mã dự án '{projectCode}' vượt quá {MaxProjectCodeLength} ký tự.");

                if (seenCodesInFile.TryGetValue(projectCode, out var prevRow))
                    rowErrors.Add($"Mã dự án '{projectCode}' bị trùng lặp với dòng {prevRow} trong file.");
                else
                    seenCodesInFile[projectCode] = rawRow.RowNumber;
            }

            var projectName = string.IsNullOrWhiteSpace(rawProjectName) ? projectCode : rawProjectName;
            if (projectName.Length > MaxProjectNameLength)
                rowErrors.Add($"Tên dự án vượt quá {MaxProjectNameLength} ký tự.");

            var pmName = ProjectsController.IsSystemRoleAccount(rawPmName) ? null : NormalizeOptional(rawPmName);

            // StartDate: StartDate col -> DepositDateFallback col -> year prefix -> today
            var startDateCell = GetCell(cells, colMap.StartDate);
            var depositCell = GetCell(cells, colMap.DepositDateFallback);
            DateOnly startDate;
            if (TryParseDateCell(startDateCell, out var parsedStart))
            {
                startDate = parsedStart;
            }
            else if (!string.IsNullOrWhiteSpace(startDateCell?.Text))
            {
                rowErrors.Add($"Ngày bắt đầu '{startDateCell.Text}' không hợp lệ.");
                startDate = InferStartDate(projectCode, today);
            }
            else if (TryParseDateCell(depositCell, out var parsedDeposit))
            {
                startDate = parsedDeposit;
            }
            else
            {
                startDate = InferStartDate(projectCode, today);
            }

            // EndDate: optional
            DateOnly? endDate = null;
            var endDateCell = GetCell(cells, colMap.EndDate);
            if (endDateCell is not null && !string.IsNullOrWhiteSpace(endDateCell.Text))
            {
                if (TryParseDateCell(endDateCell, out var parsedEnd))
                {
                    endDate = parsedEnd;
                }
                else
                {
                    rowErrors.Add($"Ngày kết thúc '{endDateCell.Text}' không hợp lệ.");
                }
            }

            // MaterialBudget: > 0 or default 1m
            var budget = 1m;
            var budgetCell = GetCell(cells, colMap.MaterialBudget);
            if (budgetCell is not null && !string.IsNullOrWhiteSpace(budgetCell.Text))
            {
                if (TryParseDecimalCell(budgetCell, out var parsedBudget))
                {
                    if (parsedBudget > WmsValueLimits.MaxMaterialBudget)
                        rowErrors.Add("Ngân sách vật tư vượt quá giới hạn cho phép.");
                    else if (parsedBudget > 0m)
                        budget = parsedBudget;
                }
                else
                {
                    rowErrors.Add($"Ngân sách vật tư '{budgetCell.Text}' không hợp lệ.");
                }
            }

            // Note: Note col or summary of Location / BoilerType / Capacity
            var note = NormalizeOptional(GetText(cells, colMap.Note));
            if (note is null)
            {
                var summaryParts = new List<string>();
                var boiler = NormalizeOptional(GetText(cells, colMap.BoilerType));
                var capacity = NormalizeOptional(GetText(cells, colMap.Capacity));
                var location = NormalizeOptional(GetText(cells, colMap.Location));
                if (boiler is not null) summaryParts.Add($"Loại lò: {boiler}");
                if (capacity is not null) summaryParts.Add($"Công suất: {capacity}");
                if (location is not null) summaryParts.Add($"Địa điểm: {location}");
                if (summaryParts.Count > 0)
                    note = string.Join(" | ", summaryParts);
            }

            var isExisting = !string.IsNullOrWhiteSpace(projectCode) && existingSet.Contains(projectCode);
            var isValid = rowErrors.Count == 0;
            var error = rowErrors.Count > 0 ? string.Join(" ", rowErrors) : null;

            var previewDto = new ProjectImportRowPreviewDto(
                RowNumber: rawRow.RowNumber,
                ProjectCode: projectCode,
                ProjectName: projectName,
                ClientName: clientName,
                Stage: stage,
                PmName: pmName,
                StartDate: startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EndDate: endDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                MaterialBudget: budget,
                Note: note,
                IsValid: isValid,
                IsExisting: isExisting,
                Error: error);

            parsedRows.Add(new ParsedRowInternal(previewDto, startDate, endDate));
        }

        var rowDtos = parsedRows.Select(r => r.Preview).ToList();
        var validCount = rowDtos.Count(r => r.IsValid);
        var existingCount = rowDtos.Count(r => r.IsValid && r.IsExisting);
        var errorCount = rowDtos.Count(r => !r.IsValid);

        var preview = new ProjectImportPreviewResponseDto(
            AvailableSheets: availableSheets,
            SelectedSheet: selectedSheet.Name,
            TotalRows: rowDtos.Count,
            ValidRows: validCount,
            ExistingRows: existingCount,
            ErrorRows: errorCount,
            Rows: rowDtos);

        return new ParsedWorkbookResult(preview, parsedRows);
    }

    private static (IXLWorksheet Sheet, List<RawExcelRow> Rows, int HeaderIndex, ColumnMap? ColMap) SelectSheetAndHeader(
        XLWorkbook workbook,
        string? requestedSheetName)
    {
        if (!string.IsNullOrWhiteSpace(requestedSheetName))
        {
            var requested = workbook.Worksheets.FirstOrDefault(
                w => string.Equals(w.Name, requestedSheetName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new DomainRuleException($"Không tìm thấy sheet '{requestedSheetName}' trong file Excel.");

            var rows = ReadSheetRows(requested);
            var (idx, map) = FindHeaderRow(rows);
            return (requested, rows, idx, map);
        }

        // Auto-select priority:
        // 1. Sheet whose name contains "Thông tin dự án" and NOT "Bản sao"
        // 2. Sheet named "Du an" / "Dự án"
        // 3. Remaining sheets in order
        var orderedSheets = workbook.Worksheets
            .OrderBy(w =>
            {
                var name = w.Name;
                if (name.Contains("Thông tin dự án", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Bản sao", StringComparison.OrdinalIgnoreCase))
                    return 0;

                var norm = NormalizeHeader(name);
                if (norm is "duan" or "danhmucduan")
                    return 1;

                return 2;
            })
            .ToList();

        foreach (var sheet in orderedSheets)
        {
            var rows = ReadSheetRows(sheet);
            var (idx, map) = FindHeaderRow(rows);
            if (idx >= 0 && map is not null)
            {
                return (sheet, rows, idx, map);
            }
        }

        var fallbackSheet = orderedSheets[0];
        var fallbackRows = ReadSheetRows(fallbackSheet);
        return (fallbackSheet, fallbackRows, -1, null);
    }

    private static XLWorkbook OpenWorkbookSafe(Stream stream)
    {
        if (stream.CanSeek)
        {
            if (stream.Length > MaxFileBytes)
                throw new DomainRuleException("File vượt quá kích thước cho phép (5MB).");
            stream.Position = 0;
        }

        var ms = new MemoryStream();
        stream.CopyTo(ms);
        if (ms.Length > MaxFileBytes)
        {
            ms.Dispose();
            throw new DomainRuleException("File vượt quá kích thước cho phép (5MB).");
        }

        ms.Position = 0;
        try
        {
            return new XLWorkbook(ms);
        }
        catch (ArgumentException)
        {
            // Google Sheets exports can contain drawings/pictures with duplicate IDs (e.g. picture ID '0')
            // which causes ClosedXML's LoadDrawings to throw ArgumentException. Strip drawings and retry.
            ms.Position = 0;
            using (var doc = SpreadsheetDocument.Open(ms, true))
            {
                var wbPart = doc.WorkbookPart;
                if (wbPart is not null)
                {
                    foreach (var wsPart in wbPart.WorksheetParts)
                    {
                        if (wsPart.DrawingsPart is not null)
                        {
                            wsPart.DeletePart(wsPart.DrawingsPart);
                        }

                        foreach (var vmlPart in wsPart.VmlDrawingParts.ToList())
                        {
                            wsPart.DeletePart(vmlPart);
                        }

                        var worksheet = wsPart.Worksheet;
                        if (worksheet is not null)
                        {
                            foreach (var drawing in worksheet.Elements<Drawing>().ToList())
                                drawing.Remove();
                            foreach (var legacy in worksheet.Elements<LegacyDrawing>().ToList())
                                legacy.Remove();
                            worksheet.Save();
                        }
                    }
                }

                doc.Save();
            }

            ms.Position = 0;
            return new XLWorkbook(ms);
        }
    }

    private static List<RawExcelRow> ReadSheetRows(IXLWorksheet sheet)
    {
        var used = sheet.RangeUsed();
        if (used is null) return [];

        var firstCol = used.FirstColumn().ColumnNumber();
        var lastCol = used.LastColumn().ColumnNumber();
        var colCount = lastCol - firstCol + 1;

        var result = new List<RawExcelRow>();
        foreach (var row in used.Rows())
        {
            var cells = new RawCell[colCount];
            for (var i = 0; i < colCount; i++)
            {
                var cell = sheet.Cell(row.RowNumber(), firstCol + i);
                cells[i] = ReadCell(cell);
            }
            result.Add(new RawExcelRow(row.RowNumber(), cells));
        }

        return result;
    }

    private static RawCell ReadCell(IXLCell cell)
    {
        var text = cell.GetFormattedString().Trim();
        DateTime? dateVal = null;
        decimal? numVal = null;

        if (cell.DataType == XLDataType.DateTime && cell.TryGetValue<DateTime>(out var dt))
        {
            dateVal = dt;
        }
        else if (cell.DataType == XLDataType.Number && cell.TryGetValue<double>(out var d))
        {
            numVal = (decimal)d;
        }

        return new RawCell(text, dateVal, numVal);
    }

    private static (int HeaderIndex, ColumnMap? ColMap) FindHeaderRow(List<RawExcelRow> rows)
    {
        var scanLimit = Math.Min(rows.Count, 20);
        for (var i = 0; i < scanLimit; i++)
        {
            var cells = rows[i].Cells;
            var map = MapColumns(cells);
            if (map.ProjectCode < 0)
                continue;

            var hasOtherColumn = map.ProjectName >= 0
                || map.ClientName >= 0
                || map.Stage >= 0
                || map.PmName >= 0
                || map.StartDate >= 0
                || map.MaterialBudget >= 0
                || map.BoilerType >= 0
                || map.Location >= 0;

            if (hasOtherColumn || cells.Count(c => !string.IsNullOrWhiteSpace(c.Text)) >= 2)
            {
                return (i, map);
            }
        }

        return (-1, null);
    }

    private static ColumnMap MapColumns(RawCell[] headers)
    {
        var norm = headers.Select(c => NormalizeHeader(c.Text)).ToArray();

        var projectCodeIdx = FindColumn(norm, -1, "tenmaduan", "maduan", "projectcode");
        if (projectCodeIdx < 0)
        {
            projectCodeIdx = FindExactColumn(norm, "code", "ma");
        }

        var projectNameIdx = FindColumn(norm, projectCodeIdx, "tenduan", "projectname");
        var clientNameIdx = FindColumn(norm, projectCodeIdx, "tenkh", "khachhang", "clientname", "customer", "client");
        var stageIdx = FindColumn(norm, projectCodeIdx, "giaidoan", "stage");
        var pmNameIdx = FindColumn(norm, projectCodeIdx, "pmchihuytruong", "chihuytruong", "salephutrach", "pmname", "nguoiphutrach");
        if (pmNameIdx < 0)
        {
            pmNameIdx = FindExactColumn(norm, "pm");
        }

        var startDateIdx = FindColumn(norm, projectCodeIdx, "ngaybatdau", "ngaykihd", "ngaykyhd", "startdate");
        var depositDateIdx = FindColumn(norm, projectCodeIdx, "ngaykhchuyencoc", "ngaychuyencoc");
        var endDateIdx = FindColumn(norm, projectCodeIdx, "ngayketthuc", "enddate");
        var budgetIdx = FindColumn(norm, projectCodeIdx, "ngansachvattu", "ngansach", "materialbudget", "budget");
        var noteIdx = FindColumn(norm, projectCodeIdx, "ghichu", "note", "notes");
        var locationIdx = FindColumn(norm, projectCodeIdx, "diadiemthicong", "diadiem");
        var boilerTypeIdx = FindColumn(norm, projectCodeIdx, "loailo");
        var capacityIdx = FindColumn(norm, projectCodeIdx, "congsuat");

        return new ColumnMap(
            projectCodeIdx,
            projectNameIdx,
            clientNameIdx,
            stageIdx,
            pmNameIdx,
            startDateIdx,
            depositDateIdx,
            endDateIdx,
            budgetIdx,
            noteIdx,
            locationIdx,
            boilerTypeIdx,
            capacityIdx);
    }

    private static int FindColumn(string[] headers, int excludeIndex, params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            for (var i = 0; i < headers.Length; i++)
            {
                if (i == excludeIndex) continue;
                var h = headers[i];
                if (!string.IsNullOrEmpty(h) && h.Contains(alias, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    private static int FindExactColumn(string[] headers, params string[] aliases)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            var h = headers[i];
            if (aliases.Any(a => string.Equals(h, a, StringComparison.OrdinalIgnoreCase)))
                return i;
        }
        return -1;
    }

    private static string NormalizeHeader(string value)
    {
        var formD = value.Trim().ToLowerInvariant()
            .Replace("đ", "d")
            .Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool IsEmptyRow(RawCell[] row) =>
        row.All(c => string.IsNullOrWhiteSpace(c.Text));

    private static bool IsSubHeaderRow(RawCell[] row, ColumnMap colMap)
    {
        var code = GetText(row, colMap.ProjectCode).Trim();
        var normCode = NormalizeHeader(code);
        if (normCode is "stt" or "no" or "maduan" or "tenmaduan")
            return true;

        if (string.IsNullOrWhiteSpace(code))
        {
            var hasSubHeaderKeyword = row.Any(c =>
            {
                var n = NormalizeHeader(c.Text);
                return n is "dukien" or "thucte" or "dot1" or "dot2" or "dot3" or "stt";
            });
            if (hasSubHeaderKeyword)
                return true;
        }

        return false;
    }

    private static RawCell? GetCell(RawCell[] row, int index) =>
        index >= 0 && index < row.Length ? row[index] : null;

    private static string GetText(RawCell[] row, int index) =>
        index >= 0 && index < row.Length ? row[index].Text : string.Empty;

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseDateCell(RawCell? cell, out DateOnly result)
    {
        result = default;
        if (cell is null) return false;

        if (cell.DateValue.HasValue)
        {
            result = DateOnly.FromDateTime(cell.DateValue.Value);
            return true;
        }

        var text = cell.Text.Trim();
        if (string.IsNullOrEmpty(text)) return false;

        if (DateOnly.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
            return true;

        var viCulture = CultureInfo.GetCultureInfo("vi-VN");
        if (DateOnly.TryParse(text, viCulture, DateTimeStyles.None, out result))
            return true;

        if (DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out result))
            return true;

        return false;
    }

    private static DateOnly InferStartDate(string projectCode, DateOnly fallback)
    {
        if (projectCode.Length >= 3
            && char.IsDigit(projectCode[0])
            && char.IsDigit(projectCode[1])
            && projectCode[2] == '-'
            && int.TryParse(projectCode.AsSpan(0, 2), out var yy))
        {
            var year = 2000 + yy;
            if (year is >= 2020 and <= 2099)
                return new DateOnly(year, 1, 1);
        }

        return fallback;
    }

    private static bool TryParseDecimalCell(RawCell cell, out decimal result)
    {
        if (cell.NumberValue.HasValue)
        {
            result = cell.NumberValue.Value;
            return true;
        }

        var raw = cell.Text.Trim()
            .Replace("đ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("VNĐ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("VND", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" ", "");

        if (string.IsNullOrEmpty(raw))
        {
            result = 0m;
            return false;
        }

        // Normalize thousand separators vs decimal point
        var normalized = raw.Replace(",", "");
        if (decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out result))
            return true;

        var viCulture = CultureInfo.GetCultureInfo("vi-VN");
        return decimal.TryParse(raw, NumberStyles.Number, viCulture, out result);
    }

    private async Task<Dictionary<string, Guid>> BuildPmLookupAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

        if (userManager is not null)
        {
            var users = await userManager.Users
                .AsNoTracking()
                .Where(u => u.DeletedAt == null && u.IsActive)
                .Select(u => new { u.Id, u.Name })
                .ToListAsync(ct);

            foreach (var u in users)
            {
                if (!string.IsNullOrWhiteSpace(u.Name) && !ProjectsController.IsSystemRoleAccount(u.Name))
                {
                    map.TryAdd(u.Name.Trim(), u.Id);
                }
            }
        }

        if (hrDb is not null)
        {
            var employees = await hrDb.Employees
                .AsNoTracking()
                .Where(e => e.DeletedAt == null && e.Status != EmployeeStatus.Resigned && e.UserId != null && e.UserId != Guid.Empty)
                .Select(e => new { e.UserId, e.FullName })
                .ToListAsync(ct);

            foreach (var emp in employees)
            {
                if (emp.UserId.HasValue && !string.IsNullOrWhiteSpace(emp.FullName) && !ProjectsController.IsSystemRoleAccount(emp.FullName))
                {
                    map.TryAdd(emp.FullName.Trim(), emp.UserId.Value);
                }
            }
        }

        return map;
    }

    private void EnsureProjectWarehouse(
        List<WmsWarehouse> existingWarehouses,
        string projectCode,
        string projectName,
        DateTime now)
    {
        var existing = existingWarehouses.FirstOrDefault(
            w => string.Equals(w.Id, projectCode, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(w.Code, projectCode, StringComparison.OrdinalIgnoreCase));

        var displayName = string.IsNullOrWhiteSpace(projectName) ? projectCode : projectName;

        if (existing is not null)
        {
            if (existing.DeletedAt != null)
            {
                existing.DeletedAt = null;
                existing.Status = "active";
            }
            existing.Name = displayName;
            existing.UpdatedAt = now;
            return;
        }

        var warehouse = new WmsWarehouse
        {
            Id = projectCode,
            Code = projectCode,
            Name = displayName,
            Group = "Kho dự án",
            Address = "",
            Branch = "",
            Manager = "",
            Status = "active",
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.WmsWarehouses.Add(warehouse);
        existingWarehouses.Add(warehouse);
    }

    #endregion
}
