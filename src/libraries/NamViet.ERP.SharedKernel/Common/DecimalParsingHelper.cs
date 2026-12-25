using System.Globalization;
using System.Text.RegularExpressions;

namespace NamViet.ERP.SharedKernel.Common;

/// <summary>
/// Phân tích chuỗi số tiền/số lượng từ Excel hoặc CSV, hỗ trợ cả định dạng nhóm hàng nghìn
/// kiểu Mỹ/Excel (#,##0 -> "5,000", "2,450,000", "125,000.50") và kiểu Việt Nam ("2.450.000", "125.000,50").
/// </summary>
public static partial class DecimalParsingHelper
{
    public static bool TryParseDecimal(string? raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim()
            .Replace(" ", string.Empty)
            .Replace("\u00A0", string.Empty)
            .Replace("VNĐ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("VND", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("đ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("₫", string.Empty, StringComparison.Ordinal);

        if (string.IsNullOrEmpty(text))
            return false;

        var hasDot = text.Contains('.');
        var hasComma = text.Contains(',');

        if (hasDot && hasComma)
        {
            if (UsGroupedDecimalRegex().IsMatch(text))
            {
                text = text.Replace(",", string.Empty);
            }
            else if (VnGroupedDecimalRegex().IsMatch(text))
            {
                text = text.Replace(".", string.Empty).Replace(',', '.');
            }
            else
            {
                return false;
            }
        }
        else if (hasComma)
        {
            if (CommaThousandsRegex().IsMatch(text))
            {
                text = text.Replace(",", string.Empty);
            }
            else if (text.Count(c => c == ',') == 1)
            {
                text = text.Replace(',', '.');
            }
            else
            {
                return false;
            }
        }
        else if (hasDot)
        {
            if (DotThousandsRegex().IsMatch(text))
            {
                text = text.Replace(".", string.Empty);
            }
            else if (text.Count(c => c == '.') > 1)
            {
                return false;
            }
        }

        return decimal.TryParse(
            text,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out value);
    }

    // VD: "2,450,000.50", "125,000.50", "-1,234.5"
    [GeneratedRegex(@"^[+-]?[1-9]\d{0,2}(,\d{3})+\.\d+$")]
    private static partial Regex UsGroupedDecimalRegex();

    // VD: "2.450.000,50", "125.000,50", "-1.234,5"
    [GeneratedRegex(@"^[+-]?[1-9]\d{0,2}(\.\d{3})+,\d+$")]
    private static partial Regex VnGroupedDecimalRegex();

    // VD: "5,000", "15,000", "95,000", "2,450,000", "-5,000"
    [GeneratedRegex(@"^[+-]?[1-9]\d{0,2}(,\d{3})+$")]
    private static partial Regex CommaThousandsRegex();

    // VD: "5.000", "15.000", "95.000", "2.450.000", "-5.000"
    [GeneratedRegex(@"^[+-]?[1-9]\d{0,2}(\.\d{3})+$")]
    private static partial Regex DotThousandsRegex();
}
