using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.SupplierEvaluation;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using System.Text.RegularExpressions;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface ISupplierExcelService
{
    byte[] BuildExcelTemplate();

    Task<(SupplierImportPreviewResponseDto? Response, string? ErrorMessage)> PreviewExcelAsync(
        Stream stream,
        string? requestedSheetName,
        CancellationToken ct = default);

    Task<(SupplierImportResultDto? Result, string? ErrorMessage)> ImportExcelAsync(
        Stream stream,
        string? requestedSheetName,
        CancellationToken ct = default);
}

public sealed class SupplierExcelService(WarehouseDbContext db) : ISupplierExcelService
{
    private static readonly char[] GroupSeparators = [',', ';'];
    private static readonly string[] PrioritySheetNames =
        ["OPTION 3", "OPTION", "MÃ NCC", "MA NCC", "NHÀ CUNG CẤP", "SUPPLIER", "FINAL"];

    public byte[] BuildExcelTemplate()
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("DanhSachNCC");

        string[] headers =
        [
            "Mã NCC (để trống tự sinh)",
            "Hạng NCC",
            "Tên nhà cung cấp",
            "Địa chỉ",
            "Mã số thuế",
            "Số điện thoại",
            "Người phụ trách",
            "Chức vụ",
            "Website",
            "Hồ sơ đính kèm",
            "Loại hình (Nhà sản xuất / Nhà phân phối / Đại lý)",
            "Phạm vi (Trong nước / Nhập khẩu)",
            "Hạn nợ (ngày)",
            "Hạn mức nợ (tiền)",
            "Điều khoản thanh toán",
            "Nhóm ngành hàng"
        ];

        for (var col = 0; col < headers.Length; col++)
        {
            var cell = ws.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E40AF");
            cell.Style.Font.FontColor = XLColor.White;
        }

        ws.Cell(2, 1).Value = "";
        ws.Cell(2, 2).Value = "NCC chính";
        ws.Cell(2, 3).Value = "Công ty TNHH Thép Hòa Phát Hưng Yên";
        ws.Cell(2, 4).Value = "Số 66 Nguyễn Du, Hai Bà Trưng, Hà Nội\nKCN Phố Nối A, Văn Lâm, Hưng Yên";
        ws.Cell(2, 5).Value = "0100123456";
        ws.Cell(2, 6).Value = "0987654321";
        ws.Cell(2, 7).Value = "Nguyễn Văn An";
        ws.Cell(2, 8).Value = "Trưởng phòng Kinh doanh";
        ws.Cell(2, 9).Value = "https://hoaphat.com.vn";
        ws.Cell(2, 10).Value = "Hồ sơ năng lực, Giấy phép kinh doanh, Catalogue";
        ws.Cell(2, 11).Value = "Nhà sản xuất";
        ws.Cell(2, 12).Value = "Trong nước";
        ws.Cell(2, 13).Value = 45;
        ws.Cell(2, 14).Value = 500000000;
        ws.Cell(2, 15).Value = "Thanh toán trong vòng 45 ngày";
        ws.Cell(2, 16).Value = "Hệ ống thép & phụ kiện hàn";

        ws.Cell(3, 1).Value = "";
        ws.Cell(3, 2).Value = "NCC phụ";
        ws.Cell(3, 3).Value = "Công ty Cổ phần Van Kitz Nhật Bản";
        ws.Cell(3, 4).Value = "1-10-1 Hamamatsu-cho, Minato-ku, Tokyo";
        ws.Cell(3, 5).Value = "0309988776";
        ws.Cell(3, 6).Value = "0903123456";
        ws.Cell(3, 7).Value = "Trần Thị Bình";
        ws.Cell(3, 8).Value = "Giám đốc Kinh doanh";
        ws.Cell(3, 9).Value = "https://kitz.co.jp";
        ws.Cell(3, 10).Value = "Catalogue";
        ws.Cell(3, 11).Value = "Nhà phân phối";
        ws.Cell(3, 12).Value = "Nhập khẩu";
        ws.Cell(3, 13).Value = 30;
        ws.Cell(3, 14).Value = 300000000;
        ws.Cell(3, 15).Value = "Net 30 kể từ ngày giao hàng";
        ws.Cell(3, 16).Value = "Hệ van công nghiệp & phụ kiện mặt bích";

        ws.Column(4).Style.Alignment.WrapText = true;
        ws.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<(SupplierImportPreviewResponseDto? Response, string? ErrorMessage)> PreviewExcelAsync(
        Stream stream,
        string? requestedSheetName,
        CancellationToken ct = default)
    {
        using var workbook = new XLWorkbook(stream);
        var (rawRows, availableSheets, selectedSheet) = ExtractSupplierRowsFromExcel(workbook, requestedSheetName);
        if (availableSheets.Count == 0)
            return (null, "File Excel không có sheet nào.");

        var (existingNames, existingCodes, existingTaxCodes) = await LoadExistingLookupsAsync(ct);

        var previewRows = new List<SupplierImportRowPreviewDto>(rawRows.Count);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTaxCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawRows)
        {
            var errorMsg = new List<string>();

            if (string.IsNullOrWhiteSpace(raw.Name))
            {
                errorMsg.Add("Tên NCC là bắt buộc");
            }
            else if (IsDuplicateName(raw.Name, existingNames, seenNames))
            {
                errorMsg.Add("Tên NCC đã tồn tại hoặc bị trùng trong file");
            }
            else
            {
                seenNames.Add(raw.Name);
            }

            if (HasExplicitCode(raw.Code))
            {
                if (IsDuplicateCode(raw.Code!, existingCodes, seenCodes))
                    errorMsg.Add($"Mã NCC '{raw.Code}' đã tồn tại trên hệ thống hoặc bị trùng trong file");
                else
                    seenCodes.Add(raw.Code!);
            }

            if (!string.IsNullOrWhiteSpace(raw.TaxCode))
            {
                if (raw.TaxCode.Length > 50)
                    errorMsg.Add("Mã số thuế tối đa 50 ký tự");
                else if (IsDuplicateTaxCode(raw.TaxCode, existingTaxCodes, seenTaxCodes))
                    errorMsg.Add($"MST '{raw.TaxCode}' đã tồn tại trên hệ thống hoặc bị trùng trong file");
                else
                    seenTaxCodes.Add(raw.TaxCode);
            }

            previewRows.Add(new SupplierImportRowPreviewDto(
                SupplierCode: string.IsNullOrWhiteSpace(raw.Code) ? "(Tự sinh)" : raw.Code,
                SupplierName: raw.Name,
                TaxCode: string.IsNullOrWhiteSpace(raw.TaxCode) ? null : raw.TaxCode,
                ContactPhone: string.IsNullOrWhiteSpace(raw.Phone) ? null : raw.Phone,
                Website: string.IsNullOrWhiteSpace(raw.Website) ? null : raw.Website,
                SupplierType: string.IsNullOrWhiteSpace(raw.SupplierType) ? null : raw.SupplierType,
                Scope: string.IsNullOrWhiteSpace(raw.Scope) ? null : raw.Scope,
                MaxDebtDays: raw.Debt,
                CreditLimit: raw.CreditLimit,
                PaymentTerms: string.IsNullOrWhiteSpace(raw.Terms) ? null : raw.Terms,
                IndustryGroups: string.IsNullOrWhiteSpace(raw.Groups) ? null : raw.Groups,
                IsValid: errorMsg.Count == 0,
                Error: errorMsg.Count > 0 ? string.Join("; ", errorMsg) : null,
                Classification: raw.Classification,
                Rating: raw.Rating,
                HeadquartersAddress: raw.HeadquartersAddress,
                FactoryAddress: raw.FactoryAddress,
                ContactName: raw.ContactName,
                ContactPosition: raw.ContactPosition,
                AttachmentNote: raw.AttachmentNote));
        }

        var total = previewRows.Count;
        var valid = previewRows.Count(r => r.IsValid);
        var errors = total - valid;

        return (new SupplierImportPreviewResponseDto(total, valid, errors, previewRows, availableSheets, selectedSheet), null);
    }

    public async Task<(SupplierImportResultDto? Result, string? ErrorMessage)> ImportExcelAsync(
        Stream stream,
        string? requestedSheetName,
        CancellationToken ct = default)
    {
        using var workbook = new XLWorkbook(stream);
        var (rawRows, availableSheets, _) = ExtractSupplierRowsFromExcel(workbook, requestedSheetName);
        if (availableSheets.Count == 0)
            return (null, "File Excel không có sheet nào.");

        var (existingNames, existingCodes, existingTaxCodes) = await LoadExistingLookupsAsync(ct);

        // Include soft-deleted supplier codes so auto-generated codes never violate unique index.
        var allCodesIncludingDeleted = await db.Suppliers.IgnoreQueryFilters()
            .Select(s => s.SupplierCode)
            .ToListAsync(ct);

        var nextSeq = ComputeNextSequence(allCodesIncludingDeleted);
        var usedCodeSet = new HashSet<string>(allCodesIncludingDeleted, StringComparer.OrdinalIgnoreCase);

        var allGroups = await db.SupplierGroups.AsNoTracking()
            .Select(g => new { g.Id, g.Name, g.ParentGroupId })
            .ToListAsync(ct);
        var groupById = allGroups.ToDictionary(g => g.Id);

        var pathMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in allGroups)
        {
            if (group.ParentGroupId is int pid && groupById.TryGetValue(pid, out var parent))
            {
                var pName = parent.Name.Trim();
                var cName = group.Name.Trim();
                pathMap.TryAdd($"{pName} > {cName}", group.Id);
                pathMap.TryAdd($"{pName} › {cName}", group.Id);
            }
        }

        // Plain-name fallback: ưu tiên Nhóm lớn nếu trùng tên giữa Nhóm lớn và Mục nhỏ;
        // nếu nhiều Mục nhỏ khác cha trùng tên mà không có Nhóm lớn cùng tên thì bỏ qua để tránh gán nhầm (yêu cầu "Cha > Con").
        var uniqueNameMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var bucket in allGroups.GroupBy(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var rootMatch = bucket.FirstOrDefault(g => g.ParentGroupId == null);
            if (rootMatch is not null)
                uniqueNameMap[bucket.Key] = rootMatch.Id;
            else if (bucket.Count() == 1)
                uniqueNameMap[bucket.Key] = bucket.First().Id;
        }

        var failedCount = 0;
        var errors = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTaxCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stagedSuppliers = new List<(Supplier Entity, RawSupplierRow Raw)>(rawRows.Count);
        var nowUtc = DateTime.UtcNow;

        foreach (var raw in rawRows)
        {
            if (string.IsNullOrWhiteSpace(raw.Name))
            {
                failedCount++;
                errors.Add($"Dòng {raw.RowIndex}: Tên nhà cung cấp không được để trống.");
                continue;
            }

            if (IsDuplicateName(raw.Name, existingNames, seenNames))
            {
                failedCount++;
                errors.Add($"Dòng {raw.RowIndex}: Tên nhà cung cấp '{raw.Name}' đã tồn tại hoặc bị trùng trong file.");
                continue;
            }

            var hasExplicitCode = HasExplicitCode(raw.Code);
            if (hasExplicitCode && IsDuplicateCode(raw.Code!, existingCodes, seenCodes))
            {
                failedCount++;
                errors.Add($"Dòng {raw.RowIndex}: Mã NCC '{raw.Code}' đã tồn tại trên hệ thống hoặc bị trùng trong file.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(raw.TaxCode))
            {
                if (raw.TaxCode.Length > 50)
                {
                    failedCount++;
                    errors.Add($"Dòng {raw.RowIndex}: Mã số thuế tối đa 50 ký tự.");
                    continue;
                }
                if (IsDuplicateTaxCode(raw.TaxCode, existingTaxCodes, seenTaxCodes))
                {
                    failedCount++;
                    errors.Add($"Dòng {raw.RowIndex}: MST '{raw.TaxCode}' đã tồn tại trên hệ thống hoặc bị trùng trong file.");
                    continue;
                }
            }

            seenNames.Add(raw.Name);
            existingNames.Add(raw.Name);

            string finalCode;
            if (hasExplicitCode)
            {
                finalCode = raw.Code!;
                seenCodes.Add(finalCode);
            }
            else
            {
                do
                {
                    finalCode = Supplier.GenerateCode(nextSeq++);
                }
                while (usedCodeSet.Contains(finalCode));
            }
            usedCodeSet.Add(finalCode);
            existingCodes.Add(finalCode);

            if (!string.IsNullOrWhiteSpace(raw.TaxCode))
            {
                seenTaxCodes.Add(raw.TaxCode);
                existingTaxCodes.Add(raw.TaxCode);
            }

            var supplier = new Supplier
            {
                SupplierCode = finalCode,
                SupplierName = raw.Name,
                TaxCode = string.IsNullOrWhiteSpace(raw.TaxCode) ? null : raw.TaxCode,
                ContactPhone = NormalizeImportedPhone(raw.Phone),
                Website = TruncateOrNull(raw.Website, 255),
                SupplierType = TruncateOrNull(raw.SupplierType, 50),
                Scope = TruncateOrNull(raw.Scope, 50),
                MaxDebtDays = raw.Debt,
                CreditLimit = raw.CreditLimit,
                PaymentTerms = string.IsNullOrWhiteSpace(raw.Terms) ? null : raw.Terms,
                Classification = TruncateOrNull(raw.Classification, 50),
                HeadquartersAddress = TruncateOrNull(raw.HeadquartersAddress, 500),
                FactoryAddress = TruncateOrNull(raw.FactoryAddress, 500),
                AttachmentNote = TruncateOrNull(raw.AttachmentNote, 1000),
                Rating = string.IsNullOrWhiteSpace(raw.Rating) ? SupplierGrades.D : raw.Rating,
                ApprovalStatus = SupplierApprovalStatuses.New,
                CreatedAt = nowUtc,
            };

            stagedSuppliers.Add((supplier, raw));
        }

        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        if (stagedSuppliers.Count > 0)
        {
            db.Suppliers.AddRange(stagedSuppliers.Select(x => x.Entity));
            await db.SaveChangesAsync(ct);

            var groupMembers = new List<SupplierGroupMember>();
            var addedPairs = new HashSet<(int SupplierId, int GroupId)>();
            var contactsToAdd = new List<SupplierContact>();
            var attachmentsToAdd = new List<SupplierAttachment>();
            foreach (var (entity, raw) in stagedSuppliers)
            {
                if (!string.IsNullOrWhiteSpace(raw.ContactName)
                    || (!string.IsNullOrWhiteSpace(raw.ContactPosition) && !string.IsNullOrWhiteSpace(entity.ContactPhone)))
                {
                    contactsToAdd.Add(new SupplierContact
                    {
                        Supplier = entity,
                        SupplierId = entity.Id,
                        FullName = !string.IsNullOrWhiteSpace(raw.ContactName) ? raw.ContactName : raw.ContactPosition!,
                        Position = TruncateOrNull(raw.ContactPosition, 150),
                        Phone = entity.ContactPhone,
                        Role = SupplierContactRoles.Primary,
                        IsPrimary = true,
                        CreatedAt = nowUtc,
                    });
                }

                attachmentsToAdd.AddRange(ExtractAttachmentLinks(raw.AttachmentNote, entity, nowUtc));

                var rawGroups = raw.Groups;
                if (string.IsNullOrWhiteSpace(rawGroups))
                    continue;

                var groupNames = rawGroups.Split(
                    GroupSeparators,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                foreach (var gn in groupNames)
                {
                    if (TryResolveGroupId(gn, pathMap, uniqueNameMap, out var groupId)
                        && addedPairs.Add((entity.Id, groupId)))
                    {
                        groupMembers.Add(new SupplierGroupMember
                        {
                            SupplierId = entity.Id,
                            SupplierGroupId = groupId,
                        });
                    }
                }
            }

            if (contactsToAdd.Count > 0)
                db.SupplierContacts.AddRange(contactsToAdd);

            if (attachmentsToAdd.Count > 0)
                db.SupplierAttachments.AddRange(attachmentsToAdd);

            if (groupMembers.Count > 0)
                db.SupplierGroupMembers.AddRange(groupMembers);

            if (contactsToAdd.Count > 0 || attachmentsToAdd.Count > 0 || groupMembers.Count > 0)
                await db.SaveChangesAsync(ct);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);

        var importedCount = stagedSuppliers.Count;
        var totalRows = importedCount + failedCount;
        return (new SupplierImportResultDto(totalRows, importedCount, failedCount, errors), null);
    }

    private async Task<(List<string> ExistingNames, List<string> ExistingCodes, List<string> ExistingTaxCodes)>
        LoadExistingLookupsAsync(CancellationToken ct)
    {
        var existingNames = await db.Suppliers.AsNoTracking()
            .Select(s => s.SupplierName)
            .ToListAsync(ct);

        var existingCodes = await db.Suppliers.AsNoTracking()
            .Select(s => s.SupplierCode)
            .ToListAsync(ct);

        var existingTaxCodes = await db.Suppliers.AsNoTracking()
            .Where(s => !string.IsNullOrEmpty(s.TaxCode))
            .Select(s => s.TaxCode!)
            .ToListAsync(ct);

        return (existingNames, existingCodes, existingTaxCodes);
    }

    private static int ComputeNextSequence(List<string> existingCodes)
    {
        var next = 1;
        foreach (var code in existingCodes)
        {
            if (Supplier.TryParseSequence(code, out var n))
                next = Math.Max(next, n + 1);
        }
        return next;
    }

    private static bool TryResolveGroupId(
        string rawToken,
        Dictionary<string, int> pathMap,
        Dictionary<string, int> uniqueNameMap,
        out int groupId)
    {
        var trimmed = rawToken.Trim();
        var sepIdx = trimmed.IndexOfAny(['>', '›']);
        if (sepIdx >= 0)
        {
            var sep = trimmed[sepIdx];
            var left = trimmed[..sepIdx].Trim();
            var right = trimmed[(sepIdx + 1)..].Trim();
            if (left.Length > 0 && right.Length > 0
                && pathMap.TryGetValue($"{left} {sep} {right}", out groupId))
            {
                return true;
            }
        }

        return uniqueNameMap.TryGetValue(trimmed, out groupId);
    }

    private static bool HasExplicitCode(string? code) =>
        !string.IsNullOrWhiteSpace(code) && !code.Equals("(Tự sinh)", StringComparison.OrdinalIgnoreCase);

    private static bool IsDuplicateName(string name, List<string> existingNames, HashSet<string> seenNames) =>
        existingNames.Any(n => Supplier.SameFoldedName(n, name)) || seenNames.Contains(name);

    private static bool IsDuplicateCode(string code, List<string> existingCodes, HashSet<string> seenCodes) =>
        existingCodes.Any(c => c.Equals(code, StringComparison.OrdinalIgnoreCase)) || seenCodes.Contains(code);

    private static bool IsDuplicateTaxCode(string taxCode, List<string> existingTaxCodes, HashSet<string> seenTaxCodes) =>
        existingTaxCodes.Any(t => t.Equals(taxCode, StringComparison.OrdinalIgnoreCase)) || seenTaxCodes.Contains(taxCode);

    private static string? NormalizeImportedPhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return null;

        try
        {
            return VietnamPhoneRules.NormalizeOptional(phone);
        }
        catch
        {
            return phone.Length <= 50 ? phone : phone[..50];
        }
    }

    private static string? TruncateOrNull(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private sealed record RawSupplierRow(
        int RowIndex,
        string? Code,
        string Name,
        string? TaxCode,
        string? Phone,
        string? Website,
        string? SupplierType,
        string? Scope,
        int Debt,
        decimal? CreditLimit,
        string? Terms,
        string? Groups,
        string? Classification = null,
        string Rating = SupplierGrades.D,
        string? HeadquartersAddress = null,
        string? FactoryAddress = null,
        string? ContactName = null,
        string? ContactPosition = null,
        string? AttachmentNote = null);

    private static (List<RawSupplierRow> Rows, List<string> AvailableSheets, string SelectedSheet)
        ExtractSupplierRowsFromExcel(XLWorkbook workbook, string? requestedSheetName)
    {
        var availableSheets = workbook.Worksheets.Select(w => w.Name).ToList();
        IXLWorksheet? ws = null;

        if (!string.IsNullOrWhiteSpace(requestedSheetName))
        {
            ws = workbook.Worksheets.FirstOrDefault(w =>
                string.Equals(w.Name.Trim(), requestedSheetName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (ws is null)
        {
            foreach (var p in PrioritySheetNames)
            {
                ws = workbook.Worksheets.FirstOrDefault(w => w.Name.Contains(p, StringComparison.OrdinalIgnoreCase));
                if (ws != null) break;
            }
        }

        ws ??= workbook.Worksheets.FirstOrDefault(w => w.RowsUsed().Any()) ?? workbook.Worksheets.FirstOrDefault();
        if (ws is null)
            return ([], availableSheets, string.Empty);

        var selectedSheet = ws.Name;
        var rows = new List<RawSupplierRow>();
        if (!ws.RowsUsed().Any())
            return (rows, availableSheets, selectedSheet);

        var maxRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        var maxCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;

        var headerCells = new Dictionary<(int Row, int Col), string>();
        for (int r = 1; r <= Math.Min(6, maxRow); r++)
        {
            var row = ws.Row(r);
            for (int c = 1; c <= Math.Min(40, maxCol); c++)
            {
                var val = row.Cell(c).GetString().Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    headerCells[(r, c)] = val;
            }
        }

        bool isOptionSheet = headerCells.Values.Any(v =>
            v.Contains("F0-F1-F2", StringComparison.OrdinalIgnoreCase) ||
            v.Contains("F0-F1-F2-F3", StringComparison.OrdinalIgnoreCase))
            || (headerCells.Values.Any(v => v.Contains("HẠNG MỤC", StringComparison.OrdinalIgnoreCase) || v.Contains("HANG MUC", StringComparison.OrdinalIgnoreCase))
                && headerCells.Values.Any(v => v.Contains("F0", StringComparison.OrdinalIgnoreCase) || v.Contains("F1", StringComparison.OrdinalIgnoreCase)));

        bool isSummarySheet = !isOptionSheet && headerCells.Values.Any(v =>
            v.Contains("MÃ NCC VER", StringComparison.OrdinalIgnoreCase) ||
            v.Contains("MA NCC VER", StringComparison.OrdinalIgnoreCase) ||
            (v.Contains("Tên NCC", StringComparison.OrdinalIgnoreCase) && headerCells.Values.Any(x => x.Contains("VER.", StringComparison.OrdinalIgnoreCase))));

        if (isOptionSheet)
        {
            ExtractOptionSheetRows(ws, maxRow, maxCol, headerCells, rows);
        }
        else if (isSummarySheet)
        {
            ExtractSummarySheetRows(ws, maxRow, maxCol, headerCells, rows);
        }
        else
        {
            ExtractStandardSheetRows(ws, maxRow, maxCol, rows);
        }

        return (rows, availableSheets, selectedSheet);
    }

    private static void ExtractOptionSheetRows(
        IXLWorksheet ws,
        int maxRow,
        int maxCol,
        Dictionary<(int Row, int Col), string> headerCells,
        List<RawSupplierRow> rows)
    {
        int codeCol = 0;
        int nameCol = 0;
        int hmCol = 0;
        int hhCol = 0;

        for (int c = 1; c <= Math.Min(40, maxCol); c++)
        {
            var c1 = headerCells.TryGetValue((1, c), out var h1) ? h1 : "";
            var c2 = headerCells.TryGetValue((2, c), out var h2) ? h2 : "";
            var combined = $"{c1} {c2}".ToUpperInvariant();

            if (codeCol == 0 && (combined.Contains("F0-F1-F2") || combined.Contains("F0-F1-F2-F3") || c1.Contains("MÃ NCC", StringComparison.OrdinalIgnoreCase) || c1.Contains("MA NCC", StringComparison.OrdinalIgnoreCase)))
                codeCol = c;

            if (nameCol == 0 && (c1.Contains("TÊN NCC", StringComparison.OrdinalIgnoreCase) || c1.Contains("TEN NCC", StringComparison.OrdinalIgnoreCase)))
                nameCol = c;

            if (hmCol == 0 && (c1.Contains("HẠNG MỤC", StringComparison.OrdinalIgnoreCase) || c1.Contains("HANG MUC", StringComparison.OrdinalIgnoreCase)))
                hmCol = c;

            if (hhCol == 0 && (c1.Contains("TÊN HÀNG HÓA", StringComparison.OrdinalIgnoreCase) || c1.Contains("TEN HANG HOA", StringComparison.OrdinalIgnoreCase) || c1.Contains("LOẠI HÀNG CHỦ YẾU", StringComparison.OrdinalIgnoreCase) || c1.Contains("LOẠI", StringComparison.OrdinalIgnoreCase)))
                hhCol = c;
        }

        for (int r = 4; r <= maxRow; r++)
        {
            var row = ws.Row(r);
            var shortName = nameCol > 0 ? row.Cell(nameCol).GetString().Trim() : "";
            var fullName = nameCol > 0 ? row.Cell(nameCol + 1).GetString().Trim() : "";
            var name = !string.IsNullOrWhiteSpace(fullName) ? fullName : shortName;

            if (string.IsNullOrWhiteSpace(name))
                continue;

            var code = codeCol > 0 ? row.Cell(codeCol).GetString().Trim() : "";

            string? hmVal = hmCol > 0 ? (!string.IsNullOrWhiteSpace(row.Cell(hmCol + 1).GetString().Trim()) ? row.Cell(hmCol + 1).GetString().Trim() : row.Cell(hmCol).GetString().Trim()) : null;
            string? hhVal = hhCol > 0 ? (!string.IsNullOrWhiteSpace(row.Cell(hhCol + 1).GetString().Trim()) ? row.Cell(hhCol + 1).GetString().Trim() : row.Cell(hhCol).GetString().Trim()) : null;

            var groupsList = new List<string>();
            if (!string.IsNullOrWhiteSpace(hmVal)) groupsList.Add(hmVal);
            if (!string.IsNullOrWhiteSpace(hhVal)) groupsList.Add(hhVal);
            var groups = groupsList.Count > 0 ? string.Join(" - ", groupsList) : null;

            rows.Add(new RawSupplierRow(
                RowIndex: r,
                Code: string.IsNullOrWhiteSpace(code) ? null : code,
                Name: name,
                TaxCode: null,
                Phone: null,
                Website: null,
                SupplierType: "Nhà phân phối",
                Scope: "Trong nước",
                Debt: 30,
                CreditLimit: null,
                Terms: null,
                Groups: groups));
        }
    }

    private static void ExtractSummarySheetRows(
        IXLWorksheet ws,
        int maxRow,
        int maxCol,
        Dictionary<(int Row, int Col), string> headerCells,
        List<RawSupplierRow> rows)
    {
        int nameCol = 0;
        int ver3Col = 0;
        int ver2Col = 0;
        int ver1Col = 0;

        for (int c = 1; c <= Math.Min(40, maxCol); c++)
        {
            var val = headerCells.TryGetValue((1, c), out var h) ? h.ToUpperInvariant() : "";
            if (val.Contains("TÊN NCC") || val.Contains("TEN NCC")) nameCol = c;
            else if (val.Contains("VER.3") || val.Contains("VER 3")) ver3Col = c;
            else if (val.Contains("VER.2") || val.Contains("VER 2")) ver2Col = c;
            else if (val.Contains("VER.1") || val.Contains("VER 1")) ver1Col = c;
        }
        if (nameCol == 0) nameCol = 2;

        for (int r = 2; r <= maxRow; r++)
        {
            var row = ws.Row(r);
            var name = nameCol > 0 ? row.Cell(nameCol).GetString().Trim() : "";
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var v3 = ver3Col > 0 ? row.Cell(ver3Col).GetString().Trim() : "";
            var v2 = ver2Col > 0 ? row.Cell(ver2Col).GetString().Trim() : "";
            var v1 = ver1Col > 0 ? row.Cell(ver1Col).GetString().Trim() : "";
            var code = !string.IsNullOrWhiteSpace(v3) ? v3 : (!string.IsNullOrWhiteSpace(v2) ? v2 : v1);

            rows.Add(new RawSupplierRow(
                RowIndex: r,
                Code: string.IsNullOrWhiteSpace(code) ? null : code,
                Name: name,
                TaxCode: null,
                Phone: null,
                Website: null,
                SupplierType: "Nhà phân phối",
                Scope: "Trong nước",
                Debt: 30,
                CreditLimit: null,
                Terms: null,
                Groups: null));
        }
    }

    private static void ExtractStandardSheetRows(
        IXLWorksheet ws,
        int maxRow,
        int maxCol,
        List<RawSupplierRow> rows)
    {
        int bestHeaderRow = 1;
        int bestMatchCount = 0;

        for (int r = 1; r <= Math.Min(5, maxRow); r++)
        {
            var row = ws.Row(r);
            int matches = 0;
            for (int c = 1; c <= Math.Min(30, maxCol); c++)
            {
                var txt = row.Cell(c).GetString().Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(txt)) continue;
                if (txt.Contains("hạng ncc") || txt.Contains("hang ncc") || txt.Contains("phân loại ncc") || txt.Contains("phan loai ncc")) matches++;
                else if (txt.Contains("mã ncc") || txt.Contains("ma ncc") || txt.Contains("supplier code")) matches++;
                else if (txt.Contains("tên ncc") || txt.Contains("tên nhà cung cấp") || txt.Contains("ten nha cung cap") || txt.Contains("supplier name") || (txt.Contains("nhà cung cấp") && !txt.Contains("loại"))) matches++;
                else if (txt.Contains("địa chỉ") || txt.Contains("dia chi") || txt.Contains("address")) matches++;
                else if (txt.Contains("mã số thuế") || txt.Contains("mst") || txt.Contains("tax code")) matches++;
                else if (txt.Contains("số điện thoại") || txt.Contains("sđt") || txt.Contains("sdt") || txt.Contains("phone")) matches++;
                else if (txt.Contains("người phụ trách") || txt.Contains("nguoi phu trach") || txt.Contains("người liên hệ") || txt.Contains("nguoi lien he") || txt.Contains("contact")) matches++;
                else if (txt.Contains("chức vụ") || txt.Contains("chuc vu") || txt.Contains("position")) matches++;
                else if (txt.Contains("website") || txt == "web") matches++;
                else if (txt.Contains("hồ sơ đính kèm") || txt.Contains("ho so dinh kem") || txt.Contains("hồ sơ") || txt.Contains("attachment")) matches++;
                else if (txt.Contains("loại hình") || txt.Contains("loại ncc")) matches++;
                else if (txt.Contains("phạm vi") || txt.Contains("scope")) matches++;
                else if (txt.Contains("hạn nợ") || txt.Contains("ngày nợ")) matches++;
                else if (txt.Contains("hạn mức")) matches++;
                else if (txt.Contains("điều khoản") || txt.Contains("thanh toán")) matches++;
                else if (txt.Contains("ngành hàng") || txt.Contains("nhóm")) matches++;
            }
            if (matches > bestMatchCount)
            {
                bestMatchCount = matches;
                bestHeaderRow = r;
            }
        }

        int colCode = 0, colGrade = 0, colName = 0, colAddress = 0, colTax = 0, colPhone = 0;
        int colContactName = 0, colContactPosition = 0, colWebsite = 0, colAttachmentNote = 0;
        int colType = 0, colScope = 0, colDebt = 0, colLimit = 0, colTerms = 0, colGroups = 0;

        if (bestMatchCount > 0)
        {
            var hRow = ws.Row(bestHeaderRow);
            for (int c = 1; c <= Math.Min(30, maxCol); c++)
            {
                var txt = hRow.Cell(c).GetString().Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(txt)) continue;

                if (colGrade == 0 && (txt.Contains("hạng ncc") || txt.Contains("hang ncc") || txt.Contains("phân loại ncc") || txt.Contains("phan loai ncc")))
                    colGrade = c;
                else if (colCode == 0 && (txt.Contains("mã ncc") || txt.Contains("ma ncc") || txt.Contains("supplier code")) && !txt.Contains("thuế"))
                    colCode = c;
                else if (colName == 0 && (txt.Contains("tên nhà cung cấp") || txt.Contains("ten nha cung cap") || txt.Contains("tên ncc") || txt.Contains("ten ncc") || txt.Contains("supplier name") || (txt.Contains("nhà cung cấp") && !txt.Contains("loại")) || txt == "tên"))
                    colName = c;
                else if (colAddress == 0 && (txt.Contains("địa chỉ") || txt.Contains("dia chi") || txt.Contains("address")))
                    colAddress = c;
                else if (colTax == 0 && (txt.Contains("mã số thuế") || txt.Contains("mst") || txt.Contains("tax code") || txt.Contains("tax")))
                    colTax = c;
                else if (colPhone == 0 && (txt.Contains("số điện thoại") || txt.Contains("sđt") || txt.Contains("sdt") || txt.Contains("phone") || txt.Contains("điện thoại")))
                    colPhone = c;
                else if (colContactName == 0 && (txt.Contains("người phụ trách") || txt.Contains("nguoi phu trach") || txt.Contains("người liên hệ") || txt.Contains("nguoi lien he") || txt.Contains("contact")))
                    colContactName = c;
                else if (colContactPosition == 0 && (txt.Contains("chức vụ") || txt.Contains("chuc vu") || txt.Contains("position")))
                    colContactPosition = c;
                else if (colWebsite == 0 && (txt.Contains("website") || txt == "web" || txt.Contains("url")))
                    colWebsite = c;
                else if (colAttachmentNote == 0 && (txt.Contains("hồ sơ đính kèm") || txt.Contains("ho so dinh kem") || txt.Contains("hồ sơ") || txt.Contains("attachment")))
                    colAttachmentNote = c;
                else if (colType == 0 && (txt.Contains("loại hình") || txt.Contains("loại ncc") || txt.Contains("loại")))
                    colType = c;
                else if (colScope == 0 && (txt.Contains("phạm vi") || txt.Contains("scope")))
                    colScope = c;
                else if (colDebt == 0 && (txt.Contains("hạn nợ") || txt.Contains("ngày nợ") || txt.Contains("debt")))
                    colDebt = c;
                else if (colLimit == 0 && (txt.Contains("hạn mức") || txt.Contains("credit limit")))
                    colLimit = c;
                else if (colTerms == 0 && (txt.Contains("điều khoản") || txt.Contains("thanh toán") || txt.Contains("terms")))
                    colTerms = c;
                else if (colGroups == 0 && (txt.Contains("ngành hàng") || txt.Contains("nhóm")))
                    colGroups = c;
            }
        }

        if (colName == 0)
        {
            colCode = 1;
            colName = 2;
            colTax = 3;
            colPhone = 4;
            colWebsite = 5;
            colType = 6;
            colScope = 7;
            colDebt = 8;
            colLimit = 9;
            colTerms = 10;
            colGroups = 11;
        }

        int dataStartRow = bestMatchCount > 0 ? bestHeaderRow + 1 : 2;

        for (int r = dataStartRow; r <= maxRow; r++)
        {
            var row = ws.Row(r);
            var name = colName > 0 ? row.Cell(colName).GetString().Trim() : "";
            var code = colCode > 0 ? row.Cell(colCode).GetString().Trim() : "";
            var gradeStr = colGrade > 0 ? row.Cell(colGrade).GetString().Trim() : "";
            var addressStr = colAddress > 0 ? row.Cell(colAddress).GetString().Trim() : "";
            var taxCode = colTax > 0 ? row.Cell(colTax).GetString().Trim() : "";
            var phone = colPhone > 0 ? row.Cell(colPhone).GetString().Trim() : "";
            var contactName = colContactName > 0 ? row.Cell(colContactName).GetString().Trim() : "";
            var contactPosition = colContactPosition > 0 ? row.Cell(colContactPosition).GetString().Trim() : "";
            var website = colWebsite > 0 ? row.Cell(colWebsite).GetString().Trim() : "";
            var attachmentNoteStr = colAttachmentNote > 0 ? row.Cell(colAttachmentNote).GetString().Trim() : "";
            var supplierType = colType > 0 ? row.Cell(colType).GetString().Trim() : "";
            var scope = colScope > 0 ? row.Cell(colScope).GetString().Trim() : "";
            var debtStr = colDebt > 0 ? row.Cell(colDebt).GetString().Trim() : "";
            var limitStr = colLimit > 0 ? row.Cell(colLimit).GetString().Trim() : "";
            var terms = colTerms > 0 ? row.Cell(colTerms).GetString().Trim() : "";
            var groups = colGroups > 0 ? row.Cell(colGroups).GetString().Trim() : "";

            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(taxCode) && string.IsNullOrWhiteSpace(phone) && string.IsNullOrWhiteSpace(code))
                continue;

            if (colCode == 1 && int.TryParse(code, out var sttNum) && sttNum == r - dataStartRow + 1)
                code = "";

            if (!int.TryParse(debtStr, out var debt) || debt <= 0)
                debt = 30;

            decimal? creditLimit = VietnameseDecimalParser.TryParse(limitStr, out var lim) && lim > 0 ? lim : null;
            var (classification, rating) = ParseClassificationAndRating(gradeStr);
            var (headquartersAddress, factoryAddress) = ParseAddresses(addressStr);
            var attachmentNote = NormalizeAttachmentNote(attachmentNoteStr);

            rows.Add(new RawSupplierRow(
                RowIndex: r,
                Code: string.IsNullOrWhiteSpace(code) ? null : code,
                Name: name,
                TaxCode: string.IsNullOrWhiteSpace(taxCode) ? null : taxCode,
                Phone: string.IsNullOrWhiteSpace(phone) ? null : phone,
                Website: string.IsNullOrWhiteSpace(website) ? null : website,
                SupplierType: string.IsNullOrWhiteSpace(supplierType) ? null : supplierType,
                Scope: string.IsNullOrWhiteSpace(scope) ? null : scope,
                Debt: debt,
                CreditLimit: creditLimit,
                Terms: string.IsNullOrWhiteSpace(terms) ? null : terms,
                Groups: string.IsNullOrWhiteSpace(groups) ? null : groups,
                Classification: classification,
                Rating: rating,
                HeadquartersAddress: headquartersAddress,
                FactoryAddress: factoryAddress,
                ContactName: string.IsNullOrWhiteSpace(contactName) ? null : contactName,
                ContactPosition: string.IsNullOrWhiteSpace(contactPosition) ? null : contactPosition,
                AttachmentNote: attachmentNote));
        }
    }

    private static (string? Classification, string Rating) ParseClassificationAndRating(string? rawGrade)
    {
        if (string.IsNullOrWhiteSpace(rawGrade))
            return (null, SupplierGrades.D);

        var cleaned = rawGrade.Trim().TrimStart('-', '•', '*').Trim();
        if (cleaned.Length == 0)
            return (null, SupplierGrades.D);

        var lower = cleaned.ToLowerInvariant();
        if (lower.Contains("ncc chính") || lower.Contains("ncc chinh") || lower == "chính" || lower == "chinh")
            return ("NCC chính", SupplierGrades.D);
        if (lower.Contains("ncc phụ") || lower.Contains("ncc phu") || lower == "phụ" || lower == "phu")
            return ("NCC phụ", SupplierGrades.D);
        if (lower.Contains("ncc dự phòng") || lower.Contains("ncc du phong") || lower == "dự phòng" || lower == "du phong")
            return ("NCC dự phòng", SupplierGrades.D);

        if (lower.Contains("hạng d") || lower.Contains("hang d") || lower.Contains("ncc mới") || lower.Contains("ncc moi"))
            return (null, SupplierGrades.D);

        string? gradeCandidate = null;
        if (cleaned.Length == 1)
            gradeCandidate = cleaned.ToUpperInvariant();
        else if (lower.StartsWith("hạng ", StringComparison.Ordinal))
            gradeCandidate = cleaned[5..].Trim().ToUpperInvariant();
        else if (lower.StartsWith("hang ", StringComparison.Ordinal))
            gradeCandidate = cleaned[5..].Trim().ToUpperInvariant();

        if (gradeCandidate is not null && SupplierGrades.All.Contains(gradeCandidate))
            return (null, gradeCandidate);

        return (null, SupplierGrades.D);
    }

    private static (string? HeadquartersAddress, string? FactoryAddress) ParseAddresses(string? rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress))
            return (null, null);

        var lines = rawAddress.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return (null, null);

        string[] hqPrefixes = ["địa chỉ trụ sở:", "dia chi tru so:", "trụ sở:", "tru so:"];
        string[] factoryPrefixes = ["địa chỉ nhà máy:", "dia chi nha may:", "nhà máy:", "nha may:"];

        var hasPrefixes = lines.Any(l =>
            hqPrefixes.Any(p => l.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || factoryPrefixes.Any(p => l.StartsWith(p, StringComparison.OrdinalIgnoreCase)));

        if (hasPrefixes)
        {
            var hqLines = new List<string>();
            var factoryLines = new List<string>();
            foreach (var line in lines)
            {
                var matchedHq = hqPrefixes.FirstOrDefault(p => line.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (matchedHq is not null)
                {
                    var val = line[matchedHq.Length..].Trim();
                    if (val.Length > 0) hqLines.Add(val);
                    continue;
                }

                var matchedFactory = factoryPrefixes.FirstOrDefault(p => line.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (matchedFactory is not null)
                {
                    var val = line[matchedFactory.Length..].Trim();
                    if (val.Length > 0) factoryLines.Add(val);
                    continue;
                }

                if (hqLines.Count == 0) hqLines.Add(line);
                else factoryLines.Add(line);
            }

            return (
                TruncateOrNull(hqLines.Count > 0 ? string.Join(", ", hqLines) : null, 500),
                TruncateOrNull(factoryLines.Count > 0 ? string.Join(", ", factoryLines) : null, 500));
        }

        if (lines.Length >= 2)
        {
            return (
                TruncateOrNull(lines[0], 500),
                TruncateOrNull(string.Join(", ", lines.Skip(1)), 500));
        }

        return (TruncateOrNull(lines[0], 500), null);
    }

    private static string? NormalizeAttachmentNote(string? rawNote)
    {
        if (string.IsNullOrWhiteSpace(rawNote))
            return null;

        var parts = rawNote.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : TruncateOrNull(string.Join(", ", parts), 1000);
    }

    private static readonly Regex UrlTokenRegex = new(@"https?://[^\s,;""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static IReadOnlyList<SupplierAttachment> ExtractAttachmentLinks(
        string? attachmentNote,
        Supplier entity,
        DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(attachmentNote))
            return [];

        var results = new List<SupplierAttachment>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var segments = attachmentNote.Split(['\r', '\n', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            var matches = UrlTokenRegex.Matches(segment);
            if (matches.Count == 0)
                continue;

            var lastEnd = 0;
            foreach (Match match in matches)
            {
                var rawUrl = match.Value.TrimEnd('.', ')', ']', '}', ',', ';');
                var labelBefore = segment[lastEnd..match.Index];
                lastEnd = match.Index + match.Length;

                if (rawUrl.Length > 500
                    || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                    || string.IsNullOrWhiteSpace(uri.Host))
                {
                    continue;
                }

                if (!seenUrls.Add(uri.AbsoluteUri))
                    continue;

                var docType = InferDocTypeFromLabel(labelBefore);
                var fileName = InferFileNameFromLabel(labelBefore, uri);

                results.Add(new SupplierAttachment
                {
                    Id = Guid.NewGuid(),
                    Supplier = entity,
                    SupplierId = entity.Id,
                    DocType = docType,
                    FileName = fileName,
                    StorageKey = uri.AbsoluteUri,
                    FileSizeBytes = 0,
                    ContentType = "text/uri-list",
                    UploadedAt = nowUtc,
                });
            }
        }

        return results;
    }

    private static string InferDocTypeFromLabel(string labelBefore)
    {
        if (string.IsNullOrWhiteSpace(labelBefore))
            return SupplierAttachmentDocTypes.Other;

        var lower = labelBefore.ToLowerInvariant();
        if (lower.Contains("gpkd") || lower.Contains("đkkd") || lower.Contains("dkkd")
            || lower.Contains("giấy phép") || lower.Contains("kinh doanh"))
        {
            return SupplierAttachmentDocTypes.BusinessLicense;
        }

        if (lower.Contains("hsnl") || lower.Contains("hồ sơ năng lực")
            || lower.Contains("năng lực") || lower.Contains("profile"))
        {
            return SupplierAttachmentDocTypes.CompanyProfile;
        }

        if (lower.Contains("catalog") || lower.Contains("catalogue") || lower.Contains("bảng giá"))
        {
            return SupplierAttachmentDocTypes.CatalogPriceList;
        }

        return SupplierAttachmentDocTypes.Other;
    }

    private static string InferFileNameFromLabel(string labelBefore, Uri uri)
    {
        var cleaned = labelBefore.Trim().TrimEnd(':', '-', '–', '|', '/').Trim();
        if (!string.IsNullOrWhiteSpace(cleaned))
        {
            if (string.Equals(cleaned, "HSNL", StringComparison.OrdinalIgnoreCase))
                return "Hồ sơ năng lực";
            if (string.Equals(cleaned, "GPKD", StringComparison.OrdinalIgnoreCase))
                return "Giấy phép kinh doanh";
            if (string.Equals(cleaned, "ĐKKD", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cleaned, "DKKD", StringComparison.OrdinalIgnoreCase))
                return "Đăng ký kinh doanh";

            return cleaned.Length > 255 ? cleaned[..255] : cleaned;
        }

        var fallback = uri.Host + (uri.AbsolutePath != "/" ? uri.AbsolutePath : string.Empty);
        return fallback.Length > 255 ? fallback[..255] : fallback;
    }
}
