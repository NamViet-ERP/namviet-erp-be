using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IExportExcelService
{
    byte[] GenerateTemplate();
    Task<ExportParseResultDto> ParseImportFileAsync(Stream stream, string fileName, CancellationToken ct = default);
}

public sealed class ExportExcelService(WarehouseDbContext db) : IExportExcelService
{
    private const int MaxDataRows = 500;
    private const int HeaderScanRows = 10;
    private const long MaxFileBytes = 10 * 1024 * 1024;

    private static readonly string[] TemplateHeaders =
    [
        "Mã vật tư",
        "Tên vật tư",
        "Đơn vị tính",
        "Số lượng",
    ];

    private static readonly HashSet<string> CodeHeaderSynonyms = new(StringComparer.Ordinal)
    {
        "ma vat tu",
        "ma vt",
        "ma hang",
    };

    private static readonly HashSet<string> NameHeaderSynonyms = new(StringComparer.Ordinal)
    {
        "ten vat tu",
        "ten hang",
        "ma ten moi",
    };

    private static readonly HashSet<string> QtyHeaderSynonyms = new(StringComparer.Ordinal)
    {
        "so luong",
        "sl",
        "s.lg",
        "slg",
    };

    public byte[] GenerateTemplate()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Phieu xuat");

        for (var col = 0; col < TemplateHeaders.Length; col++)
        {
            var cell = sheet.Cell(1, col + 1);
            cell.Value = TemplateHeaders[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#4472C4");
            cell.Style.Font.FontColor = XLColor.White;
        }

        sheet.Cell(2, 1).Value = "VD-001-0001-01";
        sheet.Cell(2, 2).Value = "(Tên tự điền theo mã — hoặc chỉ điền tên nếu chưa có mã)";
        sheet.Cell(2, 3).Value = "(ĐVT tự điền — có thể để trống)";
        sheet.Cell(2, 4).Value = 10;

        sheet.Columns().AdjustToContents();
        sheet.SheetView.FreezeRows(1);

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<ExportParseResultDto> ParseImportFileAsync(
        Stream stream,
        string fileName,
        CancellationToken ct = default)
    {
        if (stream.CanSeek && stream.Length > MaxFileBytes)
            throw new DomainRuleException("File vượt quá 10MB.");

        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var rows = extension switch
        {
            ".xlsx" or ".xls" => VoucherExcelRowReader.ReadExcelRows(stream),
            ".csv" => VoucherExcelRowReader.ReadCsvRows(stream),
            _ => throw new DomainRuleException("Chỉ chấp nhận file .xlsx, .xls hoặc .csv."),
        };

        if (rows.Count == 0)
            throw new DomainRuleException("File không có dữ liệu.");

        var (headerIndex, columnMap) = FindHeaderRow(rows);
        if (headerIndex < 0)
            throw new DomainRuleException(
                "Không tìm thấy dòng tiêu đề hợp lệ (cần cột \"Số lượng\" và \"Mã vật tư\" hoặc \"Tên vật tư\").");

        var dataRows = rows.Skip(headerIndex + 1)
            .Where(r => !r.IsHidden && !VoucherExcelRowReader.IsEmptyRow(r.Cells))
            .Take(MaxDataRows)
            .ToList();

        if (dataRows.Count == 0)
            throw new DomainRuleException("File không có dòng vật tư nào.");

        var allMaterials = await db.Materials.IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        var materialsByCode = allMaterials
            .GroupBy(m => m.MaterialCode.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var materialsByName = allMaterials
            .GroupBy(m => NormalizeMaterialName(m.MaterialName), StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var materialsByDnAlias = BuildDnAliasLookup(allMaterials);

        var errors = new List<ExportParseErrorDto>();
        var merged = new Dictionary<string, (Material Material, decimal Qty, List<int> RowNumbers)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var row in dataRows)
        {
            var code = VoucherExcelRowReader.GetCell(row.Cells, columnMap.Code).Trim();
            var name = VoucherExcelRowReader.GetCell(row.Cells, columnMap.Name).Trim();
            var rawQty = VoucherExcelRowReader.GetCell(row.Cells, columnMap.Qty);

            Material? resolved;
            if (!string.IsNullOrWhiteSpace(code))
            {
                if (!materialsByCode.TryGetValue(code, out resolved))
                {
                    errors.Add(new ExportParseErrorDto(
                        row.RowNumber,
                        "materialCode",
                        $"Không tìm thấy vật tư có mã \"{code}\" trong danh mục."));
                    continue;
                }

                if (resolved.DeletedAt != null || !resolved.IsActive)
                {
                    errors.Add(new ExportParseErrorDto(
                        row.RowNumber,
                        "materialCode",
                        $"Vật tư \"{resolved.MaterialCode}\" đã ngừng sử dụng hoặc đã bị xóa."));
                    continue;
                }
            }
            else if (!string.IsNullOrWhiteSpace(name))
            {
                var normalizedName = NormalizeMaterialName(name);
                if (normalizedName.Length == 0)
                {
                    errors.Add(new ExportParseErrorDto(
                        row.RowNumber,
                        "materialName",
                        $"Không tìm thấy vật tư \"{name}\" trong danh mục."));
                    continue;
                }

                if (materialsByName.TryGetValue(normalizedName, out var candidates))
                {
                    var activeCandidates = candidates
                        .Where(m => m.DeletedAt == null && m.IsActive)
                        .ToList();

                    if (activeCandidates.Count == 0)
                    {
                        errors.Add(new ExportParseErrorDto(
                            row.RowNumber,
                            "materialName",
                            $"Vật tư \"{name}\" đã ngừng sử dụng hoặc đã bị xóa."));
                        continue;
                    }

                    if (activeCandidates.Count > 1)
                    {
                        errors.Add(new ExportParseErrorDto(
                            row.RowNumber,
                            "materialName",
                            "Tên vật tư trùng nhiều mã, vui lòng ghi Mã vật tư."));
                        continue;
                    }

                    resolved = activeCandidates[0];
                }
                else if (materialsByDnAlias.TryGetValue(normalizedName, out var aliasCandidates))
                {
                    if (aliasCandidates.Count > 1)
                    {
                        errors.Add(new ExportParseErrorDto(
                            row.RowNumber,
                            "materialName",
                            "Tên vật tư trùng nhiều mã, vui lòng ghi Mã vật tư."));
                        continue;
                    }

                    resolved = aliasCandidates[0];
                }
                else
                {
                    errors.Add(new ExportParseErrorDto(
                        row.RowNumber,
                        "materialName",
                        $"Không tìm thấy vật tư \"{name}\" trong danh mục."));
                    continue;
                }
            }
            else
            {
                errors.Add(new ExportParseErrorDto(
                    row.RowNumber,
                    columnMap.Code >= 0 ? "materialCode" : "materialName",
                    "Thiếu mã vật tư và tên vật tư."));
                continue;
            }

            if (!VoucherExcelRowReader.TryParseQty(rawQty, out var qty))
            {
                errors.Add(new ExportParseErrorDto(
                    row.RowNumber,
                    "qty",
                    "Số lượng không hợp lệ hoặc phải lớn hơn 0."));
                continue;
            }

            if (merged.TryGetValue(resolved.MaterialCode, out var existing))
            {
                existing.RowNumbers.Add(row.RowNumber);
                merged[resolved.MaterialCode] = (existing.Material, existing.Qty + qty, existing.RowNumbers);
            }
            else
            {
                merged[resolved.MaterialCode] = (resolved, qty, [row.RowNumber]);
            }
        }

        var lines = merged.Values
            .OrderBy(v => v.RowNumbers[0])
            .Select(v => new ExportParsedLineDto(
                v.RowNumbers.ToArray(),
                v.Material.MaterialCode,
                v.Material.MaterialName,
                v.Material.Unit,
                v.Qty))
            .ToList();

        return new ExportParseResultDto(
            lines,
            errors,
            dataRows.Count,
            lines.Count);
    }

    private static readonly Regex DnAliasRegex = new(
        @"^(.*-)DN[0-9A-Za-z/.\s]+\(([^()]+)\)\s*$",
        RegexOptions.Compiled);

    private static Dictionary<string, List<Material>> BuildDnAliasLookup(List<Material> allMaterials)
    {
        var map = new Dictionary<string, List<Material>>(StringComparer.Ordinal);
        foreach (var material in allMaterials)
        {
            if (material.DeletedAt != null || !material.IsActive)
                continue;

            var match = DnAliasRegex.Match(material.MaterialName);
            if (!match.Success)
                continue;

            var alias = NormalizeMaterialName($"{match.Groups[1].Value}{match.Groups[2].Value}");
            if (alias.Length == 0)
                continue;

            if (!map.TryGetValue(alias, out var list))
            {
                list = [];
                map[alias] = list;
            }
            list.Add(material);
        }

        return map;
    }

    internal static string NormalizeMaterialName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var unified = value
            .Replace('Ф', 'Ø')
            .Replace('ф', 'Ø')
            .Replace('⁰', '°');
        return VietnameseTextSearch.Fold(unified);
    }

    private sealed record ColumnMap(int Code, int Name, int Qty);

    private static (int HeaderIndex, ColumnMap Map) FindHeaderRow(List<VoucherExcelRow> rows)
    {
        var limit = Math.Min(HeaderScanRows, rows.Count);
        for (var i = 0; i < limit; i++)
        {
            if (rows[i].IsHidden || VoucherExcelRowReader.IsEmptyRow(rows[i].Cells))
                continue;

            var map = MapColumns(rows[i].Cells);
            if (map.Qty >= 0 && (map.Code >= 0 || map.Name >= 0))
                return (i, map);
        }

        return (-1, new ColumnMap(-1, -1, -1));
    }

    private static ColumnMap MapColumns(string[] headerRow)
    {
        var code = -1;
        var name = -1;
        var qty = -1;

        for (var i = 0; i < headerRow.Length; i++)
        {
            var folded = VietnameseTextSearch.Fold(headerRow[i]);
            if (folded.Length == 0) continue;

            if (code < 0 && CodeHeaderSynonyms.Contains(folded))
                code = i;
            else if (name < 0 && NameHeaderSynonyms.Contains(folded))
                name = i;
            else if (qty < 0 && QtyHeaderSynonyms.Contains(folded))
                qty = i;
        }

        return new ColumnMap(code, name, qty);
    }
}
