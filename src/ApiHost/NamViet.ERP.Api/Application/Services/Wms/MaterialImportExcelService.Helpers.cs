using System.Text;
using ClosedXML.Excel;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;

namespace NamViet.ERP.Api.Application.Services.Wms;

public sealed partial class MaterialImportExcelService
{
    private static bool CheckIfNewCategory(
        List<MaterialCategory> categories,
        string l1, string l2, string? l3, string? l4, string? l5)
    {
        var c1 = categories.FirstOrDefault(c => c.Level == 1 && c.ParentId == null && string.Equals(c.Name.Trim(), l1.Trim(), StringComparison.OrdinalIgnoreCase));
        if (c1 is null) return true;

        var c2 = categories.FirstOrDefault(c => c.Level == 2 && c.ParentId == c1.Id && string.Equals(c.Name.Trim(), l2.Trim(), StringComparison.OrdinalIgnoreCase));
        if (c2 is null) return true;

        if (!string.IsNullOrWhiteSpace(l3) && l3.Trim() != "-")
        {
            var c3 = categories.FirstOrDefault(c => c.Level == 3 && c.ParentId == c2.Id && string.Equals(c.Name.Trim(), l3.Trim(), StringComparison.OrdinalIgnoreCase));
            if (c3 is null) return true;

            if (!string.IsNullOrWhiteSpace(l4) && l4.Trim() != "-")
            {
                var c4 = categories.FirstOrDefault(c => c.Level == 4 && c.ParentId == c3.Id && string.Equals(c.Name.Trim(), l4.Trim(), StringComparison.OrdinalIgnoreCase));
                if (c4 is null) return true;

                if (!string.IsNullOrWhiteSpace(l5) && l5.Trim() != "-")
                {
                    var c5 = categories.FirstOrDefault(c => c.Level == 5 && c.ParentId == c4.Id && string.Equals(c.Name.Trim(), l5.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (c5 is null) return true;
                }
            }
        }

        return false;
    }

    private static bool IsSubHeaderOrFormulaRow(string[] row, int codeIndex, int unitIndex = -1, int priceIndex = -1)
    {
        var code = codeIndex >= 0 && codeIndex < row.Length ? row[codeIndex].Trim().ToUpperInvariant() : string.Empty;
        if (!string.IsNullOrEmpty(code))
        {
            if (code.StartsWith("F1-F2")
                || code.Contains("MÃ HÀNG")
                || code.Contains("MA HANG")
                || code.Equals("DIỄN GIẢI")
                || code.Equals("DIEN GIAI")
                || code.StartsWith("PHI/")
                || code.StartsWith("CÔNG SUẤT")
                || code.StartsWith("CONG SUAT"))
            {
                return true;
            }
        }

        // Nếu mã rỗng, kiểm tra xem dòng này có phải là dòng tiêu đề phụ (sub-header), chú thích F-code hoặc Tiêu đề phân nhóm (Section Header) không
        if (string.IsNullOrEmpty(code))
        {
            var rowText = string.Join(" ", row.Select(NormalizeHeader));
            if (rowText.Contains("nhanhieu")
                || rowText.Contains("nuocsanxuat")
                || rowText.Contains("nhomnuoc")
                || rowText.Contains("congsuat")
                || rowText.Contains("luuluong")
                || rowText.Contains("cotap")
                || rowText.Contains("phichieurong")
                || rowText.Contains("doday")
                || rowText.Contains("chieudai")
                || rowText.Contains("f1f2")
                || string.IsNullOrWhiteSpace(rowText))
            {
                return true;
            }

            var nonEmptyCells = row.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
            if (nonEmptyCells.Count <= 1)
            {
                return true;
            }

            var unit = unitIndex >= 0 && unitIndex < row.Length ? row[unitIndex].Trim() : string.Empty;
            var price = priceIndex >= 0 && priceIndex < row.Length ? row[priceIndex].Trim() : string.Empty;

            // STT hoặc ô đầu tiên trong 2 ô đầu là số La Mã (I., II., III., IV., V., VI., ...)
            if (nonEmptyCells.Take(2).Any(c =>
                System.Text.RegularExpressions.Regex.IsMatch(c, @"^(?i:I|II|III|IV|V|VI|VII|VIII|IX|X|XI|XII|XIII|XIV|XV)[\.\s\:\-]*$")
                || (string.IsNullOrEmpty(unit) && string.IsNullOrEmpty(price) && System.Text.RegularExpressions.Regex.IsMatch(c, @"^(?i:I|II|III|IV|V|VI|VII|VIII|IX|X|XI|XII|XIII|XIV|XV)[\.\s\:\-]+\S+"))))
            {
                return true;
            }

            // Bắt đầu bằng từ khóa tiêu đề phân nhóm
            if (nonEmptyCells.Take(2).Any(c =>
            {
                var upper = c.ToUpperInvariant();
                return upper.StartsWith("PHẦN ") || upper.StartsWith("PHAN ")
                    || upper.StartsWith("MỤC ") || upper.StartsWith("MUC ")
                    || upper.StartsWith("HỆ THỐNG ") || upper.StartsWith("HE THONG ")
                    || upper.StartsWith("NHÓM ") || upper.StartsWith("NHOM ")
                    || upper.StartsWith("CHƯƠNG ") || upper.StartsWith("CHUONG ")
                    || upper.StartsWith("TIỂU MỤC ") || upper.StartsWith("TIEU MUC ");
            }))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record RawExcelRow(int RowNumber, string[] Cells);

    private static bool OriginContainsBrand(string originRaw, string brand) =>
        string.Equals(originRaw, brand, StringComparison.OrdinalIgnoreCase)
        || originRaw.StartsWith($"{brand} •", StringComparison.OrdinalIgnoreCase)
        || originRaw.StartsWith($"{brand} -", StringComparison.OrdinalIgnoreCase)
        || originRaw.StartsWith($"{brand} |", StringComparison.OrdinalIgnoreCase)
        || originRaw.StartsWith($"{brand}(", StringComparison.OrdinalIgnoreCase)
        || originRaw.Split(['•', '-', '|']).Any(p => string.Equals(p.Trim(), brand, StringComparison.OrdinalIgnoreCase));

    private static int FindHeaderRowIndex(List<RawExcelRow> rows)
    {
        for (var i = 0; i < Math.Min(10, rows.Count); i++)
        {
            var row = rows[i].Cells;
            var normalized = row.Select(CatalogExcelHelper.NormalizeHeader).ToArray();
            var hasCode = CatalogExcelHelper.FindColumn(normalized, "mavattu", "mavat tu", "ma", "sku", "materialcode", "mahanghoa", "mahang") >= 0;
            var hasName = CatalogExcelHelper.FindColumn(normalized, "tenvattu", "tenvat tu", "ten", "materialname", "tenhanghoa", "tenhang", "diengiai", "tengoi") >= 0;
            if (hasCode || (hasName && row.Length >= 3))
                return i;
        }
        return -1;
    }

    private sealed record MaterialColumnMap(
        int MaterialCode,
        int MaterialName,
        int Unit,
        int DanhMuc,
        int NhomVatTu,
        int LoaiVatTu,
        int PhanLoai,
        int Kieu,
        int Origin,
        int TechnicalSpec,
        int GeneralTechnicalSpec,
        int QualityStandard,
        int CeilingPrice,
        int AbcClass,
        int IsConsumable,
        int NhanHieu,
        int NuocSanXuat,
        int NhomNuoc,
        int PhiRong,
        int DoDay,
        int ChieuDai,
        int CongSuat,
        int LuuLuong,
        int CotAp,
        int DienAp,
        int MoTa,
        int Diengiai);

    private static MaterialColumnMap MapColumns(List<RawExcelRow> rows, int headerIndex)
    {
        var headerRowNormalized = rows[headerIndex].Cells.Select(CatalogExcelHelper.NormalizeHeader).ToArray();
        var codeColHint = CatalogExcelHelper.FindColumn(
            headerRowNormalized, "mavattu", "mavat tu", "mahanghoa", "materialcode", "mahang", "f1f2", "sku", "ma");

        var headerBlockEnd = headerIndex + 1;
        for (var r = headerIndex + 1; r < Math.Min(headerIndex + 4, rows.Count); r++)
        {
            if (codeColHint >= 0
                && !string.IsNullOrWhiteSpace(GetCell(rows[r].Cells, codeColHint))
                && !IsSubHeaderOrFormulaRow(rows[r].Cells, codeColHint))
            {
                break;
            }
            headerBlockEnd = r + 1;
        }

        var maxCols = rows[headerIndex].Cells.Length;
        for (var r = headerIndex; r < headerBlockEnd; r++)
        {
            if (rows[r].Cells.Length > maxCols) maxCols = rows[r].Cells.Length;
        }

        var combinedHeaders = new string[maxCols];
        for (var c = 0; c < maxCols; c++)
        {
            var tokens = new List<string>();
            for (var r = headerIndex; r < headerBlockEnd; r++)
            {
                if (c < rows[r].Cells.Length && !string.IsNullOrWhiteSpace(rows[r].Cells[c]))
                {
                    tokens.Add(CatalogExcelHelper.NormalizeHeader(rows[r].Cells[c]));
                }
            }
            combinedHeaders[c] = string.Join(" ", tokens);
        }

        var nhanHieuIdx = CatalogExcelHelper.FindColumn(
            combinedHeaders, "nhanhieu", "thuonghieu", "hangsx", "hangsanxuat", "brand", "maker");
        if (nhanHieuIdx < 0)
            nhanHieuIdx = CatalogExcelHelper.FindExactTokenColumn(headerRowNormalized, "hang");
        if (nhanHieuIdx < 0)
            nhanHieuIdx = CatalogExcelHelper.FindExactTokenColumn(combinedHeaders, "hang");

        return new MaterialColumnMap(
            CatalogExcelHelper.FindColumn(combinedHeaders, "mavattu", "mavat tu", "mahanghoa", "materialcode", "mahang", "f1f2", "sku", "ma"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "tenvattu", "tenvat tu", "tenhanghoa", "materialname", "tenhang", "ten"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "donvitinh", "dvt", "unit", "donvi"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "danhmuc", "danhmucvattu", "category", "f0", "cap1"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "nhomvattu", "nhomhang", "hangmuc", "nhom", "subcategory", "f1", "cap2"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "loaivattu", "loai", "f2", "cap3"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "phanloai", "f3", "cap4"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "kieu", "f4", "f8", "cap5"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "xuatxu", "origin"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "quycach", "technicalspec", "thongsokythuat", "spec"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "thongsokythuatchung", "thongsochung", "generalspec", "thongso"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "tieuchuanchatluong", "tieuchuan", "qualitystandard", "chungloai", "tengoi"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "giatran", "ceilingprice", "dongia", "gia", "price"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "abc", "phanloaiabc", "abcclass"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "tieuhao", "vattutieuhao", "isconsumable", "consumable"),
            nhanHieuIdx,
            CatalogExcelHelper.FindColumn(combinedHeaders, "nuocsanxuat", "nuocsx", "country"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "nhomnuoc", "nhomnuocg7", "nhomxuatxu", "region"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "phichieurong", "chieurong", "phi"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "doday", "thickness"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "chieudai", "length"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "congsuat", "power", "kw"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "luuluong", "flow", "m3h"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "cotap", "cotappa", "cotaph20", "pressure", "pa"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "dienap", "voltage"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "mota", "description"),
            CatalogExcelHelper.FindColumn(combinedHeaders, "diengiai")
        );
    }

    private static string NormalizeHeader(string value) => CatalogExcelHelper.NormalizeHeader(value);

    private static (List<RawExcelRow> Rows, IReadOnlyList<string> AvailableSheets, string SelectedSheet) ReadExcelRows(
        Stream stream, string? targetSheet = null)
    {
        using var workbook = new XLWorkbook(stream);
        var availableSheets = workbook.Worksheets.Select(w => w.Name).ToList();
        if (availableSheets.Count == 0)
            return ([], availableSheets, string.Empty);

        IXLWorksheet? sheet = null;

        if (!string.IsNullOrWhiteSpace(targetSheet))
        {
            var targetTrimmed = targetSheet.Trim();
            sheet = workbook.Worksheets.FirstOrDefault(w =>
                string.Equals(w.Name.Trim(), targetTrimmed, StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w =>
                w.Name.Contains(targetTrimmed, StringComparison.OrdinalIgnoreCase));
        }

        if (sheet is null)
        {
            sheet = workbook.Worksheets.FirstOrDefault(w => w.Name.Trim().Equals("KHMH", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Contains("KHMH", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Contains("kế hoạch mua hàng", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Contains("ke hoach mua hang", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Trim().Equals("FINAL", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Trim().Equals("MÃ VẬT TƯ", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Trim().Equals("MA VAT TU", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Trim().Equals("THÉP", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Contains("danh muc", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.Name.Contains("vat tu", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault(w => w.RangeUsed() != null && w.RangeUsed().RowCount() > 1)
                ?? workbook.Worksheets.First();
        }

        var selectedSheet = sheet.Name;
        var used = sheet.RangeUsed();
        if (used is null) return ([], availableSheets, selectedSheet);

        var result = new List<RawExcelRow>();
        foreach (var row in used.Rows())
        {
            var cells = new string[row.CellCount()];
            for (var c = 0; c < row.CellCount(); c++)
                cells[c] = CatalogExcelHelper.ReadCellText(row.Cell(c + 1));
            result.Add(new RawExcelRow(row.RowNumber(), cells));
        }
        return (result, availableSheets, selectedSheet);
    }

    private static List<RawExcelRow> ReadCsvRows(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var result = new List<RawExcelRow>();
        var lineNum = 1;
        while (!reader.EndOfStream)
        {
            var line = reader.ReadLine();
            if (line is null) break;
            result.Add(new RawExcelRow(lineNum++, CatalogExcelHelper.SplitCsvLine(line)));
        }
        return result;
    }

    private static bool IsEmptyRow(string[] row) => CatalogExcelHelper.IsEmptyRow(row);

    private static string GetCell(string[] row, int index) => CatalogExcelHelper.GetCell(row, index);

    private static bool IsEquipmentCategoryOrItem(
        string? danhMuc, string? nhomVatTu, string? loaiVatTu, string? name, string? code)
    {
        var combined = $"{danhMuc} {nhomVatTu} {loaiVatTu} {name} {code}".ToLowerInvariant();
        return combined.Contains("động cơ") || combined.Contains("dong co") ||
               combined.Contains("quạt") || combined.Contains("quat") ||
               combined.Contains("bơm") || combined.Contains("bom") ||
               combined.Contains("máy") || combined.Contains("may") ||
               combined.Contains("thiết bị") || combined.Contains("thiet bi") ||
               combined.Contains("biến tần") || combined.Contains("bien tan") ||
               combined.Contains("đc-") || combined.Contains("dc-");
    }

    private static bool LooksLikeDimension(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        var t = s.Trim();
        return t.Contains('Ø') ||
               t.Contains("tube", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("mm", StringComparison.OrdinalIgnoreCase) ||
               t.Contains('x') || t.Contains('X');
    }

    private static string? NormalizeAbc(string? value)
    {
        var v = value?.Trim().ToUpperInvariant();
        return v is "A" or "B" or "C" ? v : null;
    }

    private static bool ParseBool(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var r = raw.Trim().ToLowerInvariant();
        return r is "co" or "có" or "true" or "1" or "yes" or "x";
    }
}
