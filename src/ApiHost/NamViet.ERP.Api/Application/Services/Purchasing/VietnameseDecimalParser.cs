using System.Globalization;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public static class VietnameseDecimalParser
{
    private const NumberStyles DecimalStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    public static decimal? ParseNullable(string? raw) =>
        TryParse(raw, out var value) ? value : null;

    public static bool TryParse(string? raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var s = raw.Trim()
            .Replace(" ", string.Empty)
            .Replace("\u00A0", string.Empty)
            .Replace("đ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("₫", string.Empty);

        if (s.Length == 0)
            return false;

        var hasDot = s.Contains('.');
        var hasComma = s.Contains(',');

        string normalized;
        if (hasDot && hasComma)
        {
            normalized = s.LastIndexOf(',') > s.LastIndexOf('.')
                ? s.Replace(".", string.Empty).Replace(',', '.')
                : s.Replace(",", string.Empty);
        }
        else if (hasComma)
        {
            var commaCount = s.Count(c => c == ',');
            normalized = commaCount > 1
                ? s.Replace(",", string.Empty)
                : s.Replace(',', '.');
        }
        else if (hasDot)
        {
            var dotCount = s.Count(c => c == '.');
            if (dotCount > 1)
            {
                normalized = s.Replace(".", string.Empty);
            }
            else
            {
                var dotIndex = s.IndexOf('.');
                var intPart = s[..dotIndex].TrimStart('+', '-');
                var fracLen = s.Length - dotIndex - 1;
                normalized = fracLen == 3 && intPart.Length is >= 1 and <= 3 && !intPart.Equals("0", StringComparison.Ordinal)
                    ? s.Replace(".", string.Empty)
                    : s;
            }
        }
        else
        {
            normalized = s;
        }

        return decimal.TryParse(normalized, DecimalStyles, CultureInfo.InvariantCulture, out value);
    }
}
