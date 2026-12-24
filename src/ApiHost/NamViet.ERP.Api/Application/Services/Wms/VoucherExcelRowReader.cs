using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace NamViet.ERP.Api.Application.Services.Wms;

internal readonly record struct VoucherExcelRow(int RowNumber, string[] Cells, bool IsHidden);

internal static class VoucherExcelRowReader
{
    public static List<VoucherExcelRow> ReadExcelRows(Stream stream)
    {
        using var workbook = new XLWorkbook(stream);
        var sheet = workbook.Worksheets.FirstOrDefault(w => w.Visibility == XLWorksheetVisibility.Visible)
            ?? workbook.Worksheets.First();
        var used = sheet.RangeUsed();
        if (used is null) return [];

        var result = new List<VoucherExcelRow>();
        foreach (var row in used.Rows())
        {
            var isHidden = row.WorksheetRow().IsHidden;
            if (isHidden)
            {
                result.Add(new VoucherExcelRow(row.RowNumber(), [], IsHidden: true));
                continue;
            }

            var cells = new string[row.CellCount()];
            for (var c = 0; c < row.CellCount(); c++)
                cells[c] = row.Cell(c + 1).GetFormattedString().Trim();
            result.Add(new VoucherExcelRow(row.RowNumber(), cells, IsHidden: false));
        }

        return result;
    }

    public static List<VoucherExcelRow> ReadCsvRows(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var result = new List<VoucherExcelRow>();
        var rowNumber = 0;
        while (!reader.EndOfStream)
        {
            var line = reader.ReadLine();
            if (line is null) break;
            rowNumber++;
            result.Add(new VoucherExcelRow(rowNumber, SplitCsvLine(line), IsHidden: false));
        }

        return result;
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

    public static bool IsEmptyRow(string[] row) =>
        row.All(string.IsNullOrWhiteSpace);

    public static string GetCell(string[] row, int index) =>
        index >= 0 && index < row.Length ? row[index] : string.Empty;

    public static bool TryParseQty(string raw, out decimal qty)
    {
        qty = 0;
        if (!TryParseDecimal(raw, out var value)) return false;
        if (value <= 0) return false;
        qty = value;
        return true;
    }

    public static bool TryParseDecimal(string raw, out decimal value)
    {
        value = 0;
        var text = raw.Trim();
        if (string.IsNullOrEmpty(text)) return false;

        text = text.Replace(" ", string.Empty).Replace("đ", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            return true;
        if (decimal.TryParse(text, NumberStyles.Number, new CultureInfo("vi-VN"), out value))
            return true;

        return false;
    }
}
