using System.Text.RegularExpressions;

namespace NamViet.ERP.Modules.Warehouse.Application.Helpers;

public static partial class MaterialOriginHelper
{
    private static readonly HashSet<string> KnownRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "G7", "EU", "ĐNA", "Châu Á", "Châu Âu", "Bắc Mỹ", "Nam Mỹ", "Trong nước", "Nhập khẩu", "Khác"
    };

    /// <summary>Trim whitespace and clean string for origin/country of origin.</summary>
    public static string NormalizeDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Trim();
    }

    /// <summary>
    /// Split combined origin string (e.g. "Hòa Phát • Việt Nam (ĐNA)") into Brand and Origin display ("Việt Nam (ĐNA)").
    /// </summary>
    public static (string Brand, string OriginDisplay) SplitBrandAndOrigin(string? rawOrigin)
    {
        if (string.IsNullOrWhiteSpace(rawOrigin))
            return (string.Empty, string.Empty);

        var text = rawOrigin.Trim();

        var matchParen = BrandCountryRegionRegex().Match(text);
        if (matchParen.Success)
        {
            var brand = matchParen.Groups[1].Value.Trim();
            var country = matchParen.Groups[2].Value.Trim();
            var region = matchParen.Groups[3].Value.Trim();
            return (brand, FormatCountryRegion(country, region));
        }

        var matchCountryRegion = CountryRegionRegex().Match(text);
        if (matchCountryRegion.Success)
        {
            var country = matchCountryRegion.Groups[1].Value.Trim();
            var region = matchCountryRegion.Groups[2].Value.Trim();
            return (string.Empty, FormatCountryRegion(country, region));
        }

        var parts = SeparatorRegex().Split(text)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();

        if (parts.Length >= 3)
        {
            var region = string.Join(" ", parts.Skip(2)).Replace("(", string.Empty).Replace(")", string.Empty).Trim();
            return (parts[0], FormatCountryRegion(parts[1], region));
        }

        if (parts.Length == 2)
        {
            return KnownRegions.Contains(parts[1])
                ? (string.Empty, FormatCountryRegion(parts[0], parts[1]))
                : (parts[0], parts[1]);
        }

        return (string.Empty, text);
    }

    private static string FormatCountryRegion(string country, string region)
    {
        if (country.Length > 0 && region.Length > 0) return $"{country} ({region})";
        return country.Length > 0 ? country : region;
    }

    [GeneratedRegex(@"^(.+?)\s*(?:•|-|\|)\s*(.+?)\s*\((.+?)\)$")]
    private static partial Regex BrandCountryRegionRegex();

    [GeneratedRegex(@"^(.+?)\s*\((.+?)\)$")]
    private static partial Regex CountryRegionRegex();

    [GeneratedRegex(@"\s*(?:•|-|\|)\s*")]
    private static partial Regex SeparatorRegex();
}
