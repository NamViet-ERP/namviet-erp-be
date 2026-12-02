using System.Globalization;
using System.Text;

namespace NamViet.ERP.SharedKernel.Common;

/// <summary>
/// Chuẩn hóa văn bản tiếng Việt để tìm kiếm không phân biệt hoa/thường và dấu
/// (bao gồm đ/Đ -> d), đồng bộ giữa xử lý trong bộ nhớ và PostgreSQL translate().
/// </summary>
public static class VietnameseTextSearch
{
    public const string PostgresTranslateFromChars =
        "àáảãạăằắẳẵặâầấẩẫậ" +
        "ÀÁẢÃẠĂẰẮẲẴẶÂẦẤẨẪẬ" +
        "èéẻẽẹêềếểễệ" +
        "ÈÉẺẼẸÊỀẾỂỄỆ" +
        "ìíỉĩị" +
        "ÌÍỈĨỊ" +
        "òóỏõọôồốổỗộơờớởỡợ" +
        "ÒÓỎÕỌÔỒỐỔỖỘƠỜỚỞỠỢ" +
        "ùúủũụưừứửữự" +
        "ÙÚỦŨỤƯỪỨỬỮỰ" +
        "ỳýỷỹỵ" +
        "ỲÝỶỸỴ" +
        "đĐ" +
        "\u0300\u0301\u0302\u0303\u0306\u0309\u031B\u0323";

    public const string PostgresTranslateToChars =
        "aaaaaaaaaaaaaaaaa" +
        "aaaaaaaaaaaaaaaaa" +
        "eeeeeeeeeee" +
        "eeeeeeeeeee" +
        "iiiii" +
        "iiiii" +
        "ooooooooooooooooo" +
        "ooooooooooooooooo" +
        "uuuuuuuuuuu" +
        "uuuuuuuuuuu" +
        "yyyyy" +
        "yyyyy" +
        "dd";

    public static string Fold(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var formKD = value.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(formKD.Length);
        var pendingSpace = false;

        foreach (var ch in formKD)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0)
                    pendingSpace = true;
                continue;
            }

            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            switch (ch)
            {
                case 'đ':
                case 'Đ':
                    sb.Append('d');
                    break;
                default:
                    sb.Append(char.ToLowerInvariant(ch));
                    break;
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public static bool Contains(string? source, string? query)
    {
        var foldedQuery = Fold(query);
        if (foldedQuery.Length == 0)
            return false;

        var foldedSource = Fold(source);
        return foldedSource.Length > 0
            && foldedSource.Contains(foldedQuery, StringComparison.Ordinal);
    }
}
