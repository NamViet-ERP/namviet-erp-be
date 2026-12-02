using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Wms;

public static class WmsVoucherExportFilters
{
    public static List<T> FilterRows<T>(
        IReadOnlyList<T> rows,
        string? status,
        string? search,
        Func<T, string> statusSelector,
        params Func<T, string?>[] searchSelectors)
    {
        IEnumerable<T> query = rows;

        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
        {
            var normalized = status.Trim().ToLowerInvariant();
            query = query.Where(row => string.Equals(statusSelector(row), normalized, StringComparison.OrdinalIgnoreCase));
        }

        var needle = VietnameseTextSearch.Fold(search);
        if (needle.Length > 0)
        {
            query = query.Where(row =>
                searchSelectors.Any(selector =>
                    VietnameseTextSearch.Fold(selector(row)).Contains(needle, StringComparison.Ordinal)));
        }

        return query.ToList();
    }
}
