using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace NamViet.ERP.Api.Application.Services.Shared;

/// <summary>
/// Các hàm dùng chung cho Xuất/Nhập Excel & CSV của các danh mục (Vật tư, Dịch vụ & Chi phí).
/// </summary>
internal static class CatalogExcelHelper
{
    public static void WriteStyledHeaderRow(IXLWorksheet sheet, IReadOnlyList<string> headers, double? rowHeight = 26)
    {
        for (var col = 0; col < headers.Count; col++)
        {
            var cell = sheet.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F4E79");
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        }

        if (rowHeight.HasValue)
        {
            sheet.Row(1).Height = rowHeight.Value;
        }
    }

    public static void FinalizeExportTable(IXLWorksheet sheet, int dataRowCount, int columnCount)
    {
        var lastRow = Math.Max(1, dataRowCount + 1);
        var tableRange = sheet.Range(1, 1, lastRow, columnCount);
        tableRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        tableRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        tableRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#D9D9D9");
        tableRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#BFBFBF");

        sheet.Columns().AdjustToContents(12.0, 50.0);
        sheet.SheetView.FreezeRows(1);
    }

    public static string ReadCellText(IXLCell cell)
    {
        // Khi ô là số được format nhóm hàng nghìn (#,##0), GetFormattedString() sẽ làm tròn phần thập phân
        // (VD: 125000.5 -> "125,001"). Đọc giá trị số nguyên bản dạng InvariantCulture để bảo toàn round-trip,
        // đồng thời bỏ qua các format phần trăm (%) hoặc chuỗi tùy chỉnh ("0001", "mm").
        if (!cell.HasFormula && cell.DataType == XLDataType.Number)
        {
            var nf = cell.Style.NumberFormat;
            var format = nf.Format ?? string.Empty;
            var formatId = nf.NumberFormatId;
            var isThousandGroupedNumberFormat =
                !format.Contains('%')
                && !format.Contains('"')
                && (format.Contains("#,##0", StringComparison.Ordinal)
                    || format.Contains("#.##0", StringComparison.Ordinal)
                    || formatId is 3 or 4 or 37 or 38 or 39 or 40);

            if (isThousandGroupedNumberFormat && cell.TryGetValue<decimal>(out var num))
            {
                return num.ToString(CultureInfo.InvariantCulture);
            }
        }

        return cell.GetFormattedString().Trim();
    }

    public static string[] SplitCsvLine(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (ch == ',' && !inQuotes)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(ch);
        }
        cells.Add(current.ToString().Trim());
        return cells.ToArray();
    }

    public static string NormalizeHeader(string value)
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

    public static int FindColumn(string[] headers, params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            for (var i = 0; i < headers.Length; i++)
            {
                if (headers[i].Contains(alias, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    public static int FindExactTokenColumn(string[] headers, string exactToken)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            var tokens = headers[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Any(t => string.Equals(t, exactToken, StringComparison.OrdinalIgnoreCase)))
                return i;
        }
        return -1;
    }

    public static bool IsEmptyRow(string[] row) => row.All(string.IsNullOrWhiteSpace);

    public static string GetCell(string[] row, int index) =>
        index >= 0 && index < row.Length ? row[index] : string.Empty;
}
