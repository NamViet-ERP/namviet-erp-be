namespace NamViet.ERP.Modules.Warehouse.Application.Helpers;

public sealed record MaterialSortOrderRule(
    string Prefix,
    string Label,
    int SortOrder,
    bool IsActive = true);

public sealed class NaturalStringComparer : IComparer<string?>
{
    public static readonly NaturalStringComparer OrdinalIgnoreCase = new();

    private NaturalStringComparer()
    {
    }

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
            return 0;
        if (x is null)
            return -1;
        if (y is null)
            return 1;

        return CompareSpans(x.AsSpan(), y.AsSpan());
    }

    private static int CompareSpans(ReadOnlySpan<char> sx, ReadOnlySpan<char> sy)
    {
        var ix = 0;
        var iy = 0;

        while (ix < sx.Length && iy < sy.Length)
        {
            var dx = char.IsAsciiDigit(sx[ix]);
            var dy = char.IsAsciiDigit(sy[iy]);

            if (dx && dy)
            {
                var xStart = ix;
                while (ix < sx.Length && char.IsAsciiDigit(sx[ix]))
                    ix++;
                var xLen = ix - xStart;

                var yStart = iy;
                while (iy < sy.Length && char.IsAsciiDigit(sy[iy]))
                    iy++;
                var yLen = iy - yStart;

                var xSigStart = xStart;
                while (xSigStart < ix && sx[xSigStart] == '0')
                    xSigStart++;
                var xSigLen = ix - xSigStart;

                var ySigStart = yStart;
                while (ySigStart < iy && sy[ySigStart] == '0')
                    ySigStart++;
                var ySigLen = iy - ySigStart;

                var sigLenCmp = xSigLen.CompareTo(ySigLen);
                if (sigLenCmp != 0)
                    return sigLenCmp;

                for (var k = 0; k < xSigLen; k++)
                {
                    var digitCmp = sx[xSigStart + k].CompareTo(sy[ySigStart + k]);
                    if (digitCmp != 0)
                        return digitCmp;
                }

                var origLenCmp = xLen.CompareTo(yLen);
                if (origLenCmp != 0)
                    return origLenCmp;
            }
            else
            {
                var cx = char.ToUpperInvariant(sx[ix]);
                var cy = char.ToUpperInvariant(sy[iy]);
                var charCmp = cx.CompareTo(cy);
                if (charCmp != 0)
                    return charCmp;

                ix++;
                iy++;
            }
        }

        if (ix < sx.Length)
            return 1;
        if (iy < sy.Length)
            return -1;
        return 0;
    }
}

public sealed class MaterialSortOrderPlan
{
    public static readonly MaterialSortOrderPlan Empty = new([]);

    private sealed record CompiledRule(string NormalizedPrefix, int Rank);

    private readonly record struct SortKey(int Rank, string? Code, bool IsNonMaterial);

    private sealed class SortKeyComparer : IComparer<SortKey>
    {
        public static readonly SortKeyComparer Instance = new();

        public int Compare(SortKey x, SortKey y)
        {
            var rankCmp = x.Rank.CompareTo(y.Rank);
            if (rankCmp != 0)
                return rankCmp;

            if (x.Rank == int.MaxValue)
                return 0;

            return NaturalStringComparer.OrdinalIgnoreCase.Compare(x.Code, y.Code);
        }
    }

    private readonly CompiledRule[] _matchers;

    public bool HasActiveRules => ActiveRules.Count > 0;

    public IReadOnlyList<MaterialSortOrderRule> ActiveRules { get; }

    public MaterialSortOrderPlan(IEnumerable<MaterialSortOrderRule>? rules)
    {
        var orderedActive = (rules ?? [])
            .Where(r => r is not null && r.IsActive && !string.IsNullOrWhiteSpace(r.Prefix))
            .OrderBy(r => r.SortOrder)
            .Select(r => new MaterialSortOrderRule(
                r.Prefix.Trim().ToUpperInvariant(),
                r.Label?.Trim() ?? string.Empty,
                r.SortOrder,
                IsActive: true))
            .ToList();

        ActiveRules = orderedActive;

        var compiled = new List<CompiledRule>(orderedActive.Count);
        for (var i = 0; i < orderedActive.Count; i++)
            compiled.Add(new CompiledRule(orderedActive[i].Prefix, i));

        _matchers = compiled
            .OrderByDescending(c => c.NormalizedPrefix.Length)
            .ThenBy(c => c.Rank)
            .ToArray();
    }

    public int ResolveRank(string? materialCode, bool isNonMaterial = false)
    {
        if (isNonMaterial || string.IsNullOrWhiteSpace(materialCode))
            return int.MaxValue;

        if (_matchers.Length == 0)
            return int.MaxValue - 1;

        var code = materialCode.Trim().ToUpperInvariant();
        for (var i = 0; i < _matchers.Length; i++)
        {
            if (code.StartsWith(_matchers[i].NormalizedPrefix, StringComparison.Ordinal))
                return _matchers[i].Rank;
        }

        return int.MaxValue - 1;
    }

    public int CompareCodes(
        string? codeA,
        string? codeB,
        bool nonMaterialA = false,
        bool nonMaterialB = false)
    {
        var rankA = ResolveRank(codeA, nonMaterialA);
        var rankB = ResolveRank(codeB, nonMaterialB);
        var rankCmp = rankA.CompareTo(rankB);
        if (rankCmp != 0)
            return rankCmp;

        if (rankA == int.MaxValue)
            return 0;

        return NaturalStringComparer.OrdinalIgnoreCase.Compare(codeA?.Trim(), codeB?.Trim());
    }

    public List<T> Sort<T>(
        IEnumerable<T> items,
        Func<T, string?> codeSelector,
        Func<T, bool>? isNonMaterialSelector = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(codeSelector);

        return items
            .OrderBy(item =>
            {
                var code = codeSelector(item);
                var isNonMaterial = isNonMaterialSelector?.Invoke(item) ?? string.IsNullOrWhiteSpace(code);
                var rank = ResolveRank(code, isNonMaterial);
                return new SortKey(rank, code?.Trim(), isNonMaterial);
            }, SortKeyComparer.Instance)
            .ToList();
    }

    public static bool IsNonMaterialLine(string? lineType, string? materialCode)
    {
        var trimmedType = lineType?.Trim();
        return string.Equals(trimmedType, "service", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmedType, "expense", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(materialCode);
    }
}
