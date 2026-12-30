using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IWmsReportService
{
    Task<WmsMovementSummaryDto> GetMovementSummaryAsync(
        DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default);

    Task<IReadOnlyList<WmsStockReportRowDto>> GetStockReportAsync(
        string? projectCode, CancellationToken ct = default);

    Task<WmsPendingReportDto> GetPendingReportAsync(CancellationToken ct = default);

    Task<WmsAccountingSummaryReportDto> GetAccountingSummaryAsync(
        DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default);

    Task<IReadOnlyList<WmsProjectXntSummaryRowDto>> GetProjectXntSummaryAsync(
        DateOnly? dateFrom, DateOnly? dateTo, string? projectCode, string? sourceType, CancellationToken ct = default);

    Task<IReadOnlyList<WmsProjectXntDetailRowDto>> GetProjectXntDetailAsync(
        DateOnly? dateFrom, DateOnly? dateTo, string? projectCode, string? sourceType, CancellationToken ct = default);

    Task<IReadOnlyList<WmsCompanyTotalRowDto>> GetCompanyTotalAsync(
        DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default);

    byte[] BuildMovementSummaryWorkbook(WmsMovementSummaryDto summary, bool includeValues = true);
    byte[] BuildStockReportWorkbook(IReadOnlyList<WmsStockReportRowDto> rows);
    byte[] BuildPendingReportWorkbook(WmsPendingReportDto report);
    byte[] BuildAccountingWorkbook(
        WmsAccountingSummaryReportDto summary,
        IReadOnlyList<WmsProjectXntSummaryRowDto> projectSummary,
        IReadOnlyList<WmsProjectXntDetailRowDto> projectDetail,
        bool includeValues = true,
        IReadOnlyList<WmsCompanyTotalRowDto>? companyTotal = null);
}

public sealed class WmsReportService(
    WarehouseDbContext db,
    IMaterialSortOrderService? materialSortOrder = null) : IWmsReportService
{
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db);
    private static readonly string[] MovementHeaders = ["Chỉ tiêu", "Giá trị"];
    private static readonly string[] StockHeaders =
        ["Mã dự án", "Tên dự án", "Mã vật tư", "Tên vật tư", "ĐVT", "SL tồn"];
    private static readonly string[] PendingSummaryHeaders = ["Chỉ tiêu", "Số lượng"];
    private static readonly string[] PendingDetailHeaders =
        ["Loại", "Mã phiếu", "Ngày", "Người tạo", "Dự án"];

    public async Task<WmsMovementSummaryDto> GetMovementSummaryAsync(
        DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default)
    {
        var importQuery = db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Import
                        && t.ApprovalStatus == ApprovalStatus.Approved);
        var exportQuery = db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Export
                        && t.ApprovalStatus == ApprovalStatus.Approved);
        var transferQuery = db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Transfer
                        && t.ApprovalStatus == ApprovalStatus.Approved);

        var fromUtc = UtcDateRange.Start(dateFrom);
        if (fromUtc.HasValue)
        {
            importQuery = importQuery.Where(t => (t.ApprovedAt ?? t.CreatedAt) >= fromUtc.Value);
            exportQuery = exportQuery.Where(t => (t.ApprovedAt ?? t.CreatedAt) >= fromUtc.Value);
            transferQuery = transferQuery.Where(t => (t.ApprovedAt ?? t.CreatedAt) >= fromUtc.Value);
        }

        var toUtc = UtcDateRange.ExclusiveEnd(dateTo);
        if (toUtc.HasValue)
        {
            importQuery = importQuery.Where(t => (t.ApprovedAt ?? t.CreatedAt) < toUtc.Value);
            exportQuery = exportQuery.Where(t => (t.ApprovedAt ?? t.CreatedAt) < toUtc.Value);
            transferQuery = transferQuery.Where(t => (t.ApprovedAt ?? t.CreatedAt) < toUtc.Value);
        }

        var importCount = await importQuery.CountAsync(ct);
        var exportCount = await exportQuery.CountAsync(ct);
        var transferCount = await transferQuery.CountAsync(ct);

        var importValue = await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i => i.Transaction!.TransactionType == TransactionType.Import
                        && i.Transaction.ApprovalStatus == ApprovalStatus.Approved)
            .Where(i => !fromUtc.HasValue || (i.Transaction!.ApprovedAt ?? i.Transaction.CreatedAt) >= fromUtc.Value)
            .Where(i => !toUtc.HasValue || (i.Transaction!.ApprovedAt ?? i.Transaction.CreatedAt) < toUtc.Value)
            .SumAsync(i => (decimal?)(i.Quantity * (i.KgPerUnit != null && i.KgPerUnit > 0 ? i.KgPerUnit.Value : 1m) * i.UnitPrice), ct) ?? 0m;

        var exportValue = await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i => i.Transaction!.TransactionType == TransactionType.Export
                        && i.Transaction.ApprovalStatus == ApprovalStatus.Approved)
            .Where(i => !fromUtc.HasValue || (i.Transaction!.ApprovedAt ?? i.Transaction.CreatedAt) >= fromUtc.Value)
            .Where(i => !toUtc.HasValue || (i.Transaction!.ApprovedAt ?? i.Transaction.CreatedAt) < toUtc.Value)
            .SumAsync(i => (decimal?)(i.Quantity * (i.KgPerUnit != null && i.KgPerUnit > 0 ? i.KgPerUnit.Value : 1m) * i.UnitPrice), ct) ?? 0m;

        return new WmsMovementSummaryDto(importCount, importValue, exportCount, exportValue, transferCount);
    }

    public async Task<IReadOnlyList<WmsStockReportRowDto>> GetStockReportAsync(
        string? projectCode, CancellationToken ct = default)
    {
        var query = db.ProjectInventories
            .AsNoTracking()
            .Include(pi => pi.Project)
            .Include(pi => pi.Material)
            .Where(pi => pi.Project.DeletedAt == null)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(projectCode))
            query = query.Where(pi => pi.ProjectCode == projectCode);

        var rawRows = await query
            .Select(pi => new
            {
                pi.ProjectCode,
                pi.Project.ProjectName,
                pi.MaterialCode,
                pi.Material.MaterialName,
                pi.Material.Unit,
                Qty = pi.ActualImportQty - pi.ActualExportQty,
            })
            .Where(x => x.Qty > 0)
            .ToListAsync(ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return rawRows
            .OrderBy(x => x.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.MaterialCode, Comparer<string?>.Create((a, b) => sortPlan.CompareCodes(a, b)))
            .Select(r => new WmsStockReportRowDto(
                r.ProjectCode, r.ProjectName, r.MaterialCode, r.MaterialName, r.Unit, r.Qty))
            .ToList();
    }

    public async Task<WmsPendingReportDto> GetPendingReportAsync(CancellationToken ct = default)
    {
        var pendingImports = await db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Import
                        && t.ApprovalStatus == ApprovalStatus.Pending
                        && !t.IsDirectProcurement)
            .OrderByDescending(t => t.CreatedAt)
            .Take(50)
            .Select(t => new WmsPendingVoucherRowDto(
                "import",
                t.TicketCode,
                t.CreatedAt.ToString("dd/MM/yyyy"),
                t.CreatedByName,
                t.BeneficiaryProjectCode ?? t.ProjectCode))
            .ToListAsync(ct);

        var pendingExports = await db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Export
                        && t.ApprovalStatus == ApprovalStatus.Pending)
            .OrderByDescending(t => t.CreatedAt)
            .Take(50)
            .Select(t => new WmsPendingVoucherRowDto(
                "export",
                t.TicketCode,
                t.CreatedAt.ToString("dd/MM/yyyy"),
                t.CreatedByName,
                t.BeneficiaryProjectCode ?? t.ProjectCode))
            .ToListAsync(ct);

        var pendingTransfers = await db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Transfer
                        && t.ApprovalStatus == ApprovalStatus.Pending)
            .OrderByDescending(t => t.CreatedAt)
            .Take(50)
            .Select(t => new WmsPendingVoucherRowDto(
                "transfer",
                t.TicketCode,
                t.CreatedAt.ToString("dd/MM/yyyy"),
                t.CreatedByName,
                t.BeneficiaryProjectCode ?? t.ProjectCode))
            .ToListAsync(ct);

        var pendingStocktakes = await db.Stocktakes
            .AsNoTracking()
            .Where(s => s.Status == "pending")
            .OrderByDescending(s => s.CreatedAt)
            .Take(50)
            .Select(s => new WmsPendingVoucherRowDto(
                "stocktake",
                s.VoucherCode,
                s.VoucherDate.ToString("dd/MM/yyyy"),
                s.CreatedByName,
                s.WarehouseName))
            .ToListAsync(ct);

        var importCount = await db.WarehouseTransactions.CountAsync(
            t => t.TransactionType == TransactionType.Import
                 && t.ApprovalStatus == ApprovalStatus.Pending
                 && !t.IsDirectProcurement, ct);
        var exportCount = await db.WarehouseTransactions.CountAsync(
            t => t.TransactionType == TransactionType.Export && t.ApprovalStatus == ApprovalStatus.Pending, ct);
        var transferCount = await db.WarehouseTransactions.CountAsync(
            t => t.TransactionType == TransactionType.Transfer && t.ApprovalStatus == ApprovalStatus.Pending, ct);
        var stocktakeCount = await db.Stocktakes.CountAsync(s => s.Status == "pending", ct);

        var items = pendingImports
            .Concat(pendingExports)
            .Concat(pendingTransfers)
            .Concat(pendingStocktakes)
            .OrderByDescending(i => i.Date)
            .Take(100)
            .ToList();

        return new WmsPendingReportDto(importCount, exportCount, transferCount, stocktakeCount, items);
    }

    public byte[] BuildMovementSummaryWorkbook(WmsMovementSummaryDto summary, bool includeValues = true)
    {
        var rows = new List<object?[]>
        {
            new object?[] { "Số phiếu nhập", summary.ImportCount },
        };
        if (includeValues)
            rows.Add(new object?[] { "Giá trị nhập", summary.ImportValue });

        rows.Add(new object?[] { "Số phiếu xuất", summary.ExportCount });
        if (includeValues)
            rows.Add(new object?[] { "Giá trị xuất", summary.ExportValue });

        rows.Add(new object?[] { "Số phiếu chuyển", summary.TransferCount });

        return BuildWorkbook("Nhap xuat", MovementHeaders, rows);
    }

    public byte[] BuildStockReportWorkbook(IReadOnlyList<WmsStockReportRowDto> rows) =>
        BuildWorkbook(
            "Ton kho",
            StockHeaders,
            rows.Select(r => new object?[]
            {
                r.ProjectCode,
                r.ProjectName,
                r.MaterialCode,
                r.MaterialName,
                r.Unit,
                r.Qty,
            }));

    public byte[] BuildPendingReportWorkbook(WmsPendingReportDto report)
    {
        var summaryRows = new List<object?[]>
        {
            new object?[] { "Phiếu nhập chờ duyệt", report.ImportCount },
            new object?[] { "Phiếu xuất chờ duyệt", report.ExportCount },
            new object?[] { "Phiếu chuyển chờ duyệt", report.TransferCount },
            new object?[] { "Phiếu kiểm kê chờ duyệt", report.StocktakeCount },
        };

        using var workbook = new XLWorkbook();
        var summarySheet = workbook.Worksheets.Add("Tong hop");
        WriteHeaders(summarySheet, PendingSummaryHeaders);
        WriteDataRows(summarySheet, summaryRows);

        var detailSheet = workbook.Worksheets.Add("Chi tiet");
        WriteHeaders(detailSheet, PendingDetailHeaders);
        WriteDataRows(detailSheet, report.Items.Select(i => new object?[]
        {
            i.Kind, i.VoucherCode, i.Date, i.CreatedBy, i.Project ?? "",
        }));

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public async Task<WmsAccountingSummaryReportDto> GetAccountingSummaryAsync(
        DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default)
    {
        var (generalId, factoryId) = await ResolveCompanyWarehouseIdsAsync(ct);
        var companyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { generalId, factoryId };
        var fromUtc = UtcDateRange.Start(dateFrom);
        var toUtc = UtcDateRange.ExclusiveEnd(dateTo);

        var txs = await db.WarehouseTransactions
            .AsNoTracking()
            .Include(t => t.Supplier)
            .Include(t => t.Items)
            .ThenInclude(i => i.Material)
            .Where(t => t.ApprovalStatus == ApprovalStatus.Approved
                        && (t.TransactionType == TransactionType.Import
                            || t.TransactionType == TransactionType.Export
                            || t.TransactionType == TransactionType.Transfer
                            || t.TransactionType == TransactionType.LoanExport
                            || t.TransactionType == TransactionType.LoanImport))
            .Where(t => !toUtc.HasValue || (t.ApprovedAt ?? t.CreatedAt) < toUtc.Value)
            .ToListAsync(ct);

        var materials = await db.Materials
            .AsNoTracking()
            .ToDictionaryAsync(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase, ct);

        var buckets = new Dictionary<(string WarehouseId, string MaterialCode), CompanyStockAccumulator>();
        var companyImportPrices = new Dictionary<(string WarehouseId, string MaterialCode), List<(DateTime EffectiveAt, decimal UnitCost)>>();
        var anyImportPrices = new Dictionary<string, List<(DateTime EffectiveAt, decimal UnitCost)>>(StringComparer.OrdinalIgnoreCase);

        static decimal EffectiveItemUnitCost(WarehouseTransactionItem item) =>
            item.UnitPrice > 0m
                ? item.UnitPrice * (item.KgPerUnit is > 0m ? item.KgPerUnit.Value : 1m)
                : 0m;

        static void AddPricePoint(
            Dictionary<(string WarehouseId, string MaterialCode), List<(DateTime EffectiveAt, decimal UnitCost)>> map,
            string whId,
            string matCode,
            DateTime at,
            decimal cost)
        {
            var key = (whId, matCode.ToUpperInvariant());
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }
            list.Add((at, cost));
        }

        static decimal ResolveLatestUnitCost(List<(DateTime EffectiveAt, decimal UnitCost)>? points, DateTime at)
        {
            if (points is null || points.Count == 0) return 0m;
            var prior = points
                .Where(p => p.EffectiveAt <= at)
                .OrderByDescending(p => p.EffectiveAt)
                .FirstOrDefault();
            if (prior.UnitCost > 0m) return prior.UnitCost;
            return points.OrderByDescending(p => p.EffectiveAt).First().UnitCost;
        }

        CompanyStockAccumulator GetBucket(
            string warehouseId, string materialCode, string? preferredName = null, string? preferredUnit = null)
        {
            var canonicalWh = string.Equals(warehouseId, generalId, StringComparison.OrdinalIgnoreCase)
                ? generalId
                : factoryId;
            var key = (canonicalWh, materialCode.ToUpperInvariant());
            if (!buckets.TryGetValue(key, out var acc))
            {
                materials.TryGetValue(materialCode, out var mat);
                acc = new CompanyStockAccumulator(
                    canonicalWh,
                    canonicalWh == generalId ? "Kho tồn" : "Kho vật tư phụ",
                    mat?.MaterialCode ?? materialCode,
                    !string.IsNullOrWhiteSpace(preferredName) ? preferredName : mat?.MaterialName ?? materialCode,
                    !string.IsNullOrWhiteSpace(preferredUnit) ? preferredUnit : mat?.Unit ?? "");
                buckets[key] = acc;
            }
            return acc;
        }

        foreach (var t in txs)
        {
            var effectiveAt = t.ApprovedAt ?? t.CreatedAt;
            var isOpening = fromUtc.HasValue && effectiveAt < fromUtc.Value;

            foreach (var item in t.Items)
            {
                if (item.Quantity <= 0m || string.IsNullOrWhiteSpace(item.MaterialCode)) continue;
                var amount = item.TotalAmount;
                var itemUnitCost = EffectiveItemUnitCost(item);
                if (t.TransactionType == TransactionType.Import && itemUnitCost > 0m)
                {
                    if (!anyImportPrices.TryGetValue(item.MaterialCode, out var anyList))
                    {
                        anyList = [];
                        anyImportPrices[item.MaterialCode] = anyList;
                    }
                    anyList.Add((effectiveAt, itemUnitCost));
                }

                if (t.TransactionType == TransactionType.Import)
                {
                    if (!t.IsDirectProcurement
                        && !string.IsNullOrWhiteSpace(t.WarehouseId) && companyIds.Contains(t.WarehouseId.Trim())
                        && string.IsNullOrWhiteSpace(t.ProjectCode) && string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode))
                    {
                        var acc = GetBucket(t.WarehouseId.Trim(), item.MaterialCode, item.MaterialNameSnapshot, item.UnitSnapshot);
                        acc.AddImport(isOpening, item.Quantity, amount);
                        if (itemUnitCost > 0m)
                        {
                            var canonicalWh = string.Equals(t.WarehouseId.Trim(), generalId, StringComparison.OrdinalIgnoreCase)
                                ? generalId
                                : factoryId;
                            AddPricePoint(companyImportPrices, canonicalWh, item.MaterialCode, effectiveAt, itemUnitCost);
                        }
                    }
                    else if (t.IsDirectProcurement
                             && !string.IsNullOrWhiteSpace(t.WarehouseId) && companyIds.Contains(t.WarehouseId.Trim()))
                    {
                        var acc = GetBucket(t.WarehouseId.Trim(), item.MaterialCode, item.MaterialNameSnapshot, item.UnitSnapshot);
                        acc.AddExport(isOpening, item.Quantity, amount);
                    }
                }
                else if (t.TransactionType == TransactionType.Export && !t.IsFactoryDirectIssue)
                {
                    if (!string.IsNullOrWhiteSpace(t.WarehouseId) && companyIds.Contains(t.WarehouseId.Trim())
                        && string.IsNullOrWhiteSpace(t.ProjectCode))
                    {
                        var acc = GetBucket(t.WarehouseId.Trim(), item.MaterialCode, item.MaterialNameSnapshot, item.UnitSnapshot);
                        acc.AddExport(isOpening, item.Quantity, amount);
                    }
                }
                else if (t.TransactionType == TransactionType.LoanExport)
                {
                    if (!string.IsNullOrWhiteSpace(t.WarehouseId) && companyIds.Contains(t.WarehouseId.Trim()))
                    {
                        var acc = GetBucket(t.WarehouseId.Trim(), item.MaterialCode, item.MaterialNameSnapshot, item.UnitSnapshot);
                        acc.AddExport(isOpening, item.Quantity, amount);
                    }
                }
                else if (t.TransactionType == TransactionType.LoanImport)
                {
                    if (!string.IsNullOrWhiteSpace(t.WarehouseId) && companyIds.Contains(t.WarehouseId.Trim()))
                    {
                        var acc = GetBucket(t.WarehouseId.Trim(), item.MaterialCode, item.MaterialNameSnapshot, item.UnitSnapshot);
                        acc.AddImport(isOpening, item.Quantity, amount);
                    }
                }
                else if (t.TransactionType == TransactionType.Transfer)
                {
                    if (!string.IsNullOrWhiteSpace(t.FromWarehouseId) && companyIds.Contains(t.FromWarehouseId.Trim()))
                    {
                        var acc = GetBucket(t.FromWarehouseId.Trim(), item.MaterialCode, item.MaterialNameSnapshot, item.UnitSnapshot);
                        acc.AddExport(isOpening, item.Quantity, amount);
                    }
                    if (!string.IsNullOrWhiteSpace(t.ToWarehouseId) && companyIds.Contains(t.ToWarehouseId.Trim()))
                    {
                        var acc = GetBucket(t.ToWarehouseId.Trim(), item.MaterialCode, item.MaterialNameSnapshot, item.UnitSnapshot);
                        acc.AddImport(isOpening, item.Quantity, amount);
                    }
                }
            }
        }

        var stocktakes = await db.Stocktakes
            .AsNoTracking()
            .Include(s => s.Items)
            .Where(s => s.DeletedAt == null
                        && s.Status == "approved"
                        && companyIds.Contains(s.WarehouseId))
            .Where(s => !toUtc.HasValue || s.UpdatedAt < toUtc.Value)
            .OrderBy(s => s.UpdatedAt)
            .ToListAsync(ct);

        foreach (var s in stocktakes)
        {
            var effectiveAt = s.UpdatedAt;
            var isOpening = fromUtc.HasValue && effectiveAt < fromUtc.Value;

            foreach (var item in s.Items)
            {
                if (item.Diff == 0m || string.IsNullOrWhiteSpace(item.MaterialCode)) continue;

                var fallbackName = materials.ContainsKey(item.MaterialCode) ? null : item.Name;
                var acc = GetBucket(s.WarehouseId.Trim(), item.MaterialCode, fallbackName);
                var unitCost = acc.GetCurrentUnitCost(isOpening);
                if (unitCost <= 0m)
                {
                    var canonicalWh = string.Equals(s.WarehouseId.Trim(), generalId, StringComparison.OrdinalIgnoreCase)
                        ? generalId
                        : factoryId;
                    unitCost = ResolveLatestUnitCost(
                        companyImportPrices.GetValueOrDefault((canonicalWh, item.MaterialCode.ToUpperInvariant())),
                        effectiveAt);
                }
                if (unitCost <= 0m)
                {
                    unitCost = ResolveLatestUnitCost(
                        anyImportPrices.GetValueOrDefault(item.MaterialCode),
                        effectiveAt);
                }

                var stocktakeVal = Math.Round(Math.Abs(item.Diff) * unitCost, 2, MidpointRounding.AwayFromZero);
                if (item.Diff > 0m)
                    acc.AddImport(isOpening, item.Diff, stocktakeVal);
                else
                    acc.AddExport(isOpening, -item.Diff, stocktakeVal);
            }
        }

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        var rows = buckets.Values
            .Select(acc => acc.ToRow())
            .Where(r => r.OpeningQty != 0m || r.ImportQty != 0m || r.ExportQty != 0m || r.ClosingQty != 0m)
            .OrderBy(r => string.Equals(r.WarehouseId, generalId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.MaterialCode, Comparer<string?>.Create((a, b) => sortPlan.CompareCodes(a, b)))
            .ToList();

        return new WmsAccountingSummaryReportDto(dateFrom, dateTo, rows);
    }

    public async Task<IReadOnlyList<WmsProjectXntSummaryRowDto>> GetProjectXntSummaryAsync(
        DateOnly? dateFrom, DateOnly? dateTo, string? projectCode, string? sourceType, CancellationToken ct = default)
    {
        var movements = await LoadProjectMovementsAsync(dateFrom, dateTo, projectCode, sourceType, ct);

        var groups = new Dictionary<(string Project, string Material, string Source), ProjectSummaryAccumulator>();
        foreach (var m in movements)
        {
            var key = (m.ProjectCode.ToUpperInvariant(), m.MaterialCode.ToUpperInvariant(), m.SourceType);
            if (!groups.TryGetValue(key, out var acc))
            {
                acc = new ProjectSummaryAccumulator(
                    m.ProjectCode, m.ProjectName, m.MaterialCode, m.MaterialName, m.Unit, m.SourceType);
                groups[key] = acc;
            }
            acc.Add(m);
        }

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return groups.Values
            .Select(g => g.ToRow())
            .Where(r => r.OpeningQty != 0m || r.ImportQty != 0m || r.ExportQty != 0m || r.ClosingQty != 0m)
            .OrderBy(r => r.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.MaterialCode, Comparer<string?>.Create((a, b) => sortPlan.CompareCodes(a, b)))
            .ThenBy(r => r.SourceType, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<WmsProjectXntDetailRowDto>> GetProjectXntDetailAsync(
        DateOnly? dateFrom, DateOnly? dateTo, string? projectCode, string? sourceType, CancellationToken ct = default)
    {
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        var movements = await LoadProjectMovementsAsync(dateFrom, dateTo, projectCode, sourceType, ct);
        return movements
            .Where(m => !m.IsOpening)
            .OrderBy(m => m.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.EffectiveAt)
            .ThenBy(m => m.TicketCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.MaterialCode, Comparer<string?>.Create((a, b) => sortPlan.CompareCodes(a, b)))
            .ThenBy(m => m.ItemId)
            .Select(m =>
            {
                var unitPrice = m.Qty > 0m ? Math.Round(m.Amount / m.Qty, 2, MidpointRounding.AwayFromZero) : 0m;
                return new WmsProjectXntDetailRowDto(
                    m.ProjectCode,
                    m.ProjectName,
                    m.EffectiveAt.ToString("dd/MM/yyyy"),
                    m.TicketCode,
                    m.MaterialCode,
                    m.MaterialName,
                    m.Unit,
                    m.WarehouseName,
                    m.SourceType,
                    m.IsImport ? m.Qty : 0m,
                    m.IsImport ? unitPrice : 0m,
                    m.IsImport ? m.Amount : 0m,
                    m.IsExport ? m.Qty : 0m,
                    m.IsExport ? unitPrice : 0m,
                    m.IsExport ? m.Amount : 0m,
                    m.SupplierName,
                    m.InvoiceNumber,
                    m.ExportPurpose,
                    m.ExportPurposeLabel,
                    m.CreatedBy,
                    m.ApprovedBy);
            })
            .ToList();
    }

    public async Task<IReadOnlyList<WmsCompanyTotalRowDto>> GetCompanyTotalAsync(
        DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default)
    {
        var (generalId, factoryId) = await ResolveCompanyWarehouseIdsAsync(ct);
        var accounting = await GetAccountingSummaryAsync(dateFrom, dateTo, ct);
        var projectSummary = await GetProjectXntSummaryAsync(dateFrom, dateTo, null, null, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return BuildCompanyTotalRows(accounting, projectSummary, generalId, factoryId, sortPlan);
    }

    private static List<WmsCompanyTotalRowDto> BuildCompanyTotalRows(
        WmsAccountingSummaryReportDto summary,
        IReadOnlyList<WmsProjectXntSummaryRowDto> projectSummary,
        string generalId,
        string factoryId,
        MaterialSortOrderPlan? sortPlan = null)
    {
        var buckets = new Dictionary<string, CompanyTotalAccumulator>(StringComparer.OrdinalIgnoreCase);

        CompanyTotalAccumulator GetOrCreate(string materialCode, string materialName, string unit)
        {
            var key = materialCode.Trim();
            if (!buckets.TryGetValue(key, out var acc))
            {
                acc = new CompanyTotalAccumulator(key, materialName, unit);
                buckets[key] = acc;
            }
            else
            {
                acc.FillMetadataIfMissing(materialName, unit);
            }
            return acc;
        }

        foreach (var row in summary.Rows)
        {
            if (string.IsNullOrWhiteSpace(row.MaterialCode)) continue;
            var acc = GetOrCreate(row.MaterialCode, row.MaterialName, row.Unit);
            var isGeneral = string.Equals(row.WarehouseId, generalId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.WarehouseId, WmsWarehouseIds.General, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.WarehouseName, "Kho tồn", StringComparison.OrdinalIgnoreCase);
            var isFactory = string.Equals(row.WarehouseId, factoryId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.WarehouseId, WmsWarehouseIds.Factory, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.WarehouseName, "Kho vật tư phụ", StringComparison.OrdinalIgnoreCase);

            if (isGeneral)
            {
                acc.GeneralQty += row.ClosingQty;
                acc.GeneralValue += row.ClosingValue;
            }
            else if (isFactory)
            {
                acc.FactoryQty += row.ClosingQty;
                acc.FactoryValue += row.ClosingValue;
            }
        }

        foreach (var row in projectSummary)
        {
            if (string.IsNullOrWhiteSpace(row.MaterialCode)) continue;
            var acc = GetOrCreate(row.MaterialCode, row.MaterialName, row.Unit);
            acc.ProjectQty += row.ClosingQty;
            acc.ProjectValue += row.ClosingValue;
        }

        var activeSortPlan = sortPlan ?? MaterialSortOrderPlan.Empty;
        return buckets.Values
            .Select(b => b.ToRow())
            .Where(r => r.GeneralQty != 0m || r.ProjectQty != 0m || r.FactoryQty != 0m || r.TotalQty != 0m)
            .OrderBy(r => r.MaterialCode, Comparer<string?>.Create((a, b) => activeSortPlan.CompareCodes(a, b)))
            .ToList();
    }

    public byte[] BuildAccountingWorkbook(
        WmsAccountingSummaryReportDto summary,
        IReadOnlyList<WmsProjectXntSummaryRowDto> projectSummary,
        IReadOnlyList<WmsProjectXntDetailRowDto> projectDetail,
        bool includeValues = true,
        IReadOnlyList<WmsCompanyTotalRowDto>? companyTotal = null)
    {
        using var workbook = new XLWorkbook();

        // Sheet 1: TỔNG HỢP TỒN KHO
        var s1 = workbook.Worksheets.Add("TỔNG HỢP TỒN KHO");
        var s1Headers = includeValues
            ? new[]
            {
                "Mã kho", "Tên kho", "Mã vật tư", "Tên vật tư", "ĐVT",
                "SL đầu kỳ", "Giá trị đầu kỳ", "SL nhập", "Giá trị nhập",
                "SL xuất", "Giá trị xuất", "SL cuối kỳ", "Giá trị cuối kỳ"
            }
            : new[]
            {
                "Mã kho", "Tên kho", "Mã vật tư", "Tên vật tư", "ĐVT",
                "SL đầu kỳ", "SL nhập", "SL xuất", "SL cuối kỳ"
            };
        WriteStyledHeaders(s1, s1Headers);
        var r1 = 2;
        foreach (var row in summary.Rows)
        {
            if (includeValues)
            {
                WriteTypedRow(s1, r1++,
                    row.WarehouseId, row.WarehouseName, row.MaterialCode, row.MaterialName, row.Unit,
                    row.OpeningQty, row.OpeningValue, row.ImportQty, row.ImportValue,
                    row.ExportQty, row.ExportValue, row.ClosingQty, row.ClosingValue);
            }
            else
            {
                WriteTypedRow(s1, r1++,
                    row.WarehouseId, row.WarehouseName, row.MaterialCode, row.MaterialName, row.Unit,
                    row.OpeningQty, row.ImportQty, row.ExportQty, row.ClosingQty);
            }
        }
        s1.Columns().AdjustToContents();

        // Sheet 2: TỔNG XUẤT NHẬP TỒN DỰ ÁN
        var s2 = workbook.Worksheets.Add("TỔNG XUẤT NHẬP TỒN DỰ ÁN");
        var s2Headers = includeValues
            ? new[]
            {
                "Mã dự án", "Tên dự án", "Mã vật tư", "Tên vật tư", "ĐVT", "Nguồn",
                "Kho nhập", "Kho xuất",
                "SL đầu kỳ", "Giá trị đầu kỳ", "SL nhập", "Giá trị nhập",
                "SL xuất", "Giá trị xuất", "SL cuối kỳ", "Giá trị cuối kỳ"
            }
            : new[]
            {
                "Mã dự án", "Tên dự án", "Mã vật tư", "Tên vật tư", "ĐVT", "Nguồn",
                "Kho nhập", "Kho xuất",
                "SL đầu kỳ", "SL nhập", "SL xuất", "SL cuối kỳ"
            };
        WriteStyledHeaders(s2, s2Headers);
        var r2 = 2;
        foreach (var row in projectSummary)
        {
            var sourceLabel = row.SourceType == "direct" ? "Xuất thẳng công trình" : "Qua kho";
            if (includeValues)
            {
                WriteTypedRow(s2, r2++,
                    row.ProjectCode, row.ProjectName, row.MaterialCode, row.MaterialName, row.Unit, sourceLabel,
                    row.ImportWarehouseName, row.ExportWarehouseName,
                    row.OpeningQty, row.OpeningValue, row.ImportQty, row.ImportValue,
                    row.ExportQty, row.ExportValue, row.ClosingQty, row.ClosingValue);
            }
            else
            {
                WriteTypedRow(s2, r2++,
                    row.ProjectCode, row.ProjectName, row.MaterialCode, row.MaterialName, row.Unit, sourceLabel,
                    row.ImportWarehouseName, row.ExportWarehouseName,
                    row.OpeningQty, row.ImportQty, row.ExportQty, row.ClosingQty);
            }
        }
        s2.Columns().AdjustToContents();

        // Sheet 3: CHI TIẾT XUẤT NHẬP TỒN DỰ ÁN
        var s3 = workbook.Worksheets.Add("CHI TIẾT XUẤT NHẬP TỒN DỰ ÁN");
        var s3Headers = includeValues
            ? new[]
            {
                "Mã dự án", "Tên dự án", "Ngày duyệt", "Số chứng từ", "NCC", "Số hóa đơn", "Mục đích xuất",
                "Mã vật tư", "Tên vật tư", "ĐVT", "Kho", "Nguồn",
                "SL nhập", "Đơn giá nhập", "Thành tiền nhập",
                "SL xuất", "Đơn giá xuất", "Thành tiền xuất",
                "Người lập", "Người duyệt"
            }
            : new[]
            {
                "Mã dự án", "Tên dự án", "Ngày duyệt", "Số chứng từ", "NCC", "Số hóa đơn", "Mục đích xuất",
                "Mã vật tư", "Tên vật tư", "ĐVT", "Kho", "Nguồn", "SL nhập", "SL xuất",
                "Người lập", "Người duyệt"
            };
        WriteStyledHeaders(s3, s3Headers);
        var r3 = 2;
        foreach (var row in projectDetail)
        {
            var sourceLabel = row.SourceType == "direct" ? "Xuất thẳng công trình" : "Qua kho";
            if (includeValues)
            {
                WriteTypedRow(s3, r3++,
                    row.ProjectCode, row.ProjectName, row.ApprovedDate, row.TicketCode,
                    row.SupplierName ?? "", row.InvoiceNumber ?? "", row.ExportPurposeLabel ?? "",
                    row.MaterialCode, row.MaterialName, row.Unit, row.WarehouseName, sourceLabel,
                    row.ImportQty, row.ImportUnitPrice, row.ImportAmount,
                    row.ExportQty, row.ExportUnitPrice, row.ExportAmount,
                    row.CreatedBy ?? "", row.ApprovedBy ?? "");
            }
            else
            {
                WriteTypedRow(s3, r3++,
                    row.ProjectCode, row.ProjectName, row.ApprovedDate, row.TicketCode,
                    row.SupplierName ?? "", row.InvoiceNumber ?? "", row.ExportPurposeLabel ?? "",
                    row.MaterialCode, row.MaterialName, row.Unit, row.WarehouseName, sourceLabel,
                    row.ImportQty, row.ExportQty,
                    row.CreatedBy ?? "", row.ApprovedBy ?? "");
            }
        }
        s3.Columns().AdjustToContents();

        // Sheet 4: Tong hop Kho tong
        var companyTotalRows = companyTotal
            ?? BuildCompanyTotalRows(summary, projectSummary, WmsWarehouseIds.General, WmsWarehouseIds.Factory);
        var s4 = workbook.Worksheets.Add("Tong hop Kho tong");
        var s4Headers = includeValues
            ? new[]
            {
                "Mã vật tư", "Tên vật tư", "ĐVT",
                "SL Kho tồn", "GT Kho tồn",
                "SL Kho dự án", "GT Kho dự án",
                "SL Kho vật tư phụ", "GT Kho vật tư phụ",
                "Tổng SL Kho tổng", "Tổng GT Kho tổng"
            }
            : new[]
            {
                "Mã vật tư", "Tên vật tư", "ĐVT",
                "SL Kho tồn", "SL Kho dự án", "SL Kho vật tư phụ", "Tổng SL Kho tổng"
            };
        WriteStyledHeaders(s4, s4Headers);
        var r4 = 2;
        foreach (var row in companyTotalRows)
        {
            if (includeValues)
            {
                WriteTypedRow(s4, r4++,
                    row.MaterialCode, row.MaterialName, row.Unit,
                    row.GeneralQty, row.GeneralValue,
                    row.ProjectQty, row.ProjectValue,
                    row.FactoryQty, row.FactoryValue,
                    row.TotalQty, row.TotalValue);
            }
            else
            {
                WriteTypedRow(s4, r4++,
                    row.MaterialCode, row.MaterialName, row.Unit,
                    row.GeneralQty, row.ProjectQty, row.FactoryQty, row.TotalQty);
            }
        }
        s4.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private async Task<(string GeneralId, string FactoryId)> ResolveCompanyWarehouseIdsAsync(CancellationToken ct)
    {
        var settings = await db.WmsSettings
            .AsNoTracking()
            .Where(s => s.Key == WmsSettingsKeys.GeneralWarehouseId || s.Key == WmsSettingsKeys.FactoryWarehouseId)
            .ToListAsync(ct);

        var generalId = settings.FirstOrDefault(s => s.Key == WmsSettingsKeys.GeneralWarehouseId)?.Value?.Trim().Trim('"');
        var factoryId = settings.FirstOrDefault(s => s.Key == WmsSettingsKeys.FactoryWarehouseId)?.Value?.Trim().Trim('"');

        return (
            string.IsNullOrWhiteSpace(generalId) ? WmsWarehouseIds.General : generalId,
            string.IsNullOrWhiteSpace(factoryId) ? WmsWarehouseIds.Factory : factoryId);
    }

    private async Task<List<ProjectMovementLine>> LoadProjectMovementsAsync(
        DateOnly? dateFrom,
        DateOnly? dateTo,
        string? projectCode,
        string? sourceType,
        CancellationToken ct)
    {
        var (generalId, factoryId) = await ResolveCompanyWarehouseIdsAsync(ct);
        var companyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { generalId, factoryId };
        var fromUtc = UtcDateRange.Start(dateFrom);
        var toUtc = UtcDateRange.ExclusiveEnd(dateTo);

        var txs = await db.WarehouseTransactions
            .AsNoTracking()
            .Include(t => t.Supplier)
            .Include(t => t.Items)
            .ThenInclude(i => i.Material)
            .Where(t => t.ApprovalStatus == ApprovalStatus.Approved
                        && (t.TransactionType == TransactionType.Import
                            || t.TransactionType == TransactionType.Export
                            || t.TransactionType == TransactionType.Transfer
                            || t.TransactionType == TransactionType.ExportReturn))
            .Where(t => !toUtc.HasValue || (t.ApprovedAt ?? t.CreatedAt) < toUtc.Value)
            .ToListAsync(ct);

        var projects = await db.Projects
            .AsNoTracking()
            .ToDictionaryAsync(p => p.ProjectCode, p => p.ProjectName, StringComparer.OrdinalIgnoreCase, ct);

        var materials = await db.Materials
            .AsNoTracking()
            .ToDictionaryAsync(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase, ct);

        var linkedDirectImports = txs
            .Where(t => t.TransactionType == TransactionType.Export
                        && t.IsDirectProcurement
                        && !string.IsNullOrWhiteSpace(t.LinkedTicketCode))
            .Select(t => t.LinkedTicketCode!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string ResolveWhName(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "";
            var trimmed = id.Trim();
            if (string.Equals(trimmed, generalId, StringComparison.OrdinalIgnoreCase)) return "Kho tồn";
            if (string.Equals(trimmed, factoryId, StringComparison.OrdinalIgnoreCase)) return "Kho vật tư phụ";
            return projects.TryGetValue(trimmed, out var pName) ? pName : trimmed;
        }

        var result = new List<ProjectMovementLine>();

        void AddLine(
            string projCode,
            WarehouseTransaction t,
            WarehouseTransactionItem item,
            string srcType,
            string whName,
            bool isImport,
            bool isExport,
            bool isOpening,
            DateTime effectiveAt)
        {
            if (string.IsNullOrWhiteSpace(projCode) || companyIds.Contains(projCode.Trim()))
                return;

            var trimmedProj = projCode.Trim();
            if (!string.IsNullOrWhiteSpace(projectCode)
                && !string.Equals(trimmedProj, projectCode.Trim(), StringComparison.OrdinalIgnoreCase))
                return;

            if (!string.IsNullOrWhiteSpace(sourceType)
                && !string.Equals(srcType, sourceType.Trim(), StringComparison.OrdinalIgnoreCase))
                return;

            projects.TryGetValue(trimmedProj, out var projName);
            materials.TryGetValue(item.MaterialCode, out var mat);
            var supplierName = !string.IsNullOrWhiteSpace(item.SupplierName)
                ? item.SupplierName.Trim()
                : (!string.IsNullOrWhiteSpace(t.SupplierName)
                    ? t.SupplierName.Trim()
                    : t.Supplier?.SupplierName?.Trim());
            var invoiceNumber = string.IsNullOrWhiteSpace(t.InvoiceNumber) ? null : t.InvoiceNumber.Trim();
            var exportPurpose = FactoryExportPurposes.Normalize(t.ExportPurpose);
            var exportPurposeLabel = FactoryExportPurposes.DisplayLabel(exportPurpose);
            var createdBy = string.IsNullOrWhiteSpace(t.CreatedByName) ? null : t.CreatedByName.Trim();
            var approvedBy = string.IsNullOrWhiteSpace(t.ApprovedByName) ? null : t.ApprovedByName.Trim();

            result.Add(new ProjectMovementLine(
                trimmedProj,
                projName ?? trimmedProj,
                mat?.MaterialCode ?? item.MaterialCode,
                item.MaterialNameSnapshot ?? mat?.MaterialName ?? item.MaterialCode,
                item.UnitSnapshot ?? mat?.Unit ?? "",
                srcType,
                whName,
                t.TicketCode,
                item.Id,
                effectiveAt,
                isOpening,
                isImport,
                isExport,
                item.Quantity,
                item.TotalAmount,
                supplierName,
                invoiceNumber,
                exportPurpose,
                exportPurposeLabel,
                createdBy,
                approvedBy));
        }

        foreach (var t in txs)
        {
            var effectiveAt = t.ApprovedAt ?? t.CreatedAt;
            var isOpening = fromUtc.HasValue && effectiveAt < fromUtc.Value;
            var srcType = (t.IsDirectProcurement || t.IsFactoryDirectIssue) ? "direct" : "warehouse";

            foreach (var item in t.Items)
            {
                if (item.Quantity <= 0m || string.IsNullOrWhiteSpace(item.MaterialCode)) continue;

                if (t.TransactionType == TransactionType.Import)
                {
                    var targetProj = t.ProjectCode ?? t.BeneficiaryProjectCode;
                    if (string.IsNullOrWhiteSpace(targetProj)) continue;

                    var whName = t.IsDirectProcurement
                        ? "Xuất thẳng công trình"
                        : (!string.IsNullOrWhiteSpace(t.WarehouseId) ? ResolveWhName(t.WarehouseId) : "Nhập kho dự án");

                    var emitBoth = t.IsDirectProcurement && !linkedDirectImports.Contains(t.TicketCode);
                    AddLine(targetProj, t, item, srcType, whName, isImport: true, isExport: emitBoth, isOpening, effectiveAt);
                }
                else if (t.TransactionType == TransactionType.Export)
                {
                    var targetProj = t.ProjectCode ?? t.BeneficiaryProjectCode;
                    if (string.IsNullOrWhiteSpace(targetProj)) continue;

                    var whName = (t.IsDirectProcurement || t.IsFactoryDirectIssue)
                        ? "Xuất thẳng công trình"
                        : "Xuất kho dự án";
                    AddLine(targetProj, t, item, srcType, whName, isImport: false, isExport: true, isOpening, effectiveAt);
                }
                else if (t.TransactionType == TransactionType.Transfer)
                {
                    var toProj = !string.IsNullOrWhiteSpace(t.ToWarehouseId) && !companyIds.Contains(t.ToWarehouseId.Trim())
                        ? t.ToWarehouseId.Trim()
                        : (!string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode) && !companyIds.Contains(t.BeneficiaryProjectCode.Trim())
                            ? t.BeneficiaryProjectCode.Trim()
                            : null);

                    if (!string.IsNullOrWhiteSpace(toProj))
                    {
                        var fromName = !string.IsNullOrWhiteSpace(t.FromWarehouseId)
                            ? ResolveWhName(t.FromWarehouseId)
                            : "Chuyển kho";
                        AddLine(toProj, t, item, srcType, fromName, isImport: true, isExport: t.IsFactoryDirectIssue, isOpening, effectiveAt);
                    }

                    var fromProj = !string.IsNullOrWhiteSpace(t.FromWarehouseId) && !companyIds.Contains(t.FromWarehouseId.Trim())
                        ? t.FromWarehouseId.Trim()
                        : null;

                    if (!string.IsNullOrWhiteSpace(fromProj))
                    {
                        var toName = !string.IsNullOrWhiteSpace(t.ToWarehouseId)
                            ? ResolveWhName(t.ToWarehouseId)
                            : "Chuyển kho";
                        AddLine(fromProj, t, item, srcType, toName, isImport: false, isExport: true, isOpening, effectiveAt);
                    }
                }
                else if (t.TransactionType == TransactionType.ExportReturn)
                {
                    var targetProj = t.ProjectCode ?? t.BeneficiaryProjectCode;
                    if (string.IsNullOrWhiteSpace(targetProj)) continue;
                    AddLine(targetProj, t, item, srcType, "Hoàn trả kho dự án", isImport: true, isExport: false, isOpening, effectiveAt);
                }
            }
        }

        var projectUnitPrices = new Dictionary<(string ProjectCode, string MaterialCode), List<(DateTime EffectiveAt, decimal UnitCost)>>();
        var companyFallbackPrices = new Dictionary<string, List<(DateTime EffectiveAt, decimal UnitCost)>>(StringComparer.OrdinalIgnoreCase);

        static void AddProjectPrice(
            Dictionary<(string ProjectCode, string MaterialCode), List<(DateTime EffectiveAt, decimal UnitCost)>> map,
            string proj,
            string matCode,
            DateTime at,
            decimal cost)
        {
            var key = (proj.ToUpperInvariant(), matCode.ToUpperInvariant());
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }
            list.Add((at, cost));
        }

        foreach (var t in txs)
        {
            var effectiveAt = t.ApprovedAt ?? t.CreatedAt;
            foreach (var item in t.Items)
            {
                if (item.Quantity <= 0m || string.IsNullOrWhiteSpace(item.MaterialCode)) continue;
                var unitCost = item.UnitPrice > 0m
                    ? item.UnitPrice * (item.KgPerUnit is > 0m ? item.KgPerUnit.Value : 1m)
                    : 0m;
                if (unitCost <= 0m) continue;

                if (t.TransactionType == TransactionType.Import
                    && !string.IsNullOrWhiteSpace(t.WarehouseId)
                    && companyIds.Contains(t.WarehouseId.Trim())
                    && string.IsNullOrWhiteSpace(t.ProjectCode)
                    && string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode))
                {
                    if (!companyFallbackPrices.TryGetValue(item.MaterialCode, out var list))
                    {
                        list = [];
                        companyFallbackPrices[item.MaterialCode] = list;
                    }
                    list.Add((effectiveAt, unitCost));
                }

                var targetProj = t.ProjectCode ?? t.BeneficiaryProjectCode;
                if (!string.IsNullOrWhiteSpace(targetProj) && !companyIds.Contains(targetProj.Trim()))
                    AddProjectPrice(projectUnitPrices, targetProj.Trim(), item.MaterialCode, effectiveAt, unitCost);

                if (t.TransactionType == TransactionType.Transfer)
                {
                    var toProj = !string.IsNullOrWhiteSpace(t.ToWarehouseId) && !companyIds.Contains(t.ToWarehouseId.Trim())
                        ? t.ToWarehouseId.Trim()
                        : null;
                    if (!string.IsNullOrWhiteSpace(toProj))
                        AddProjectPrice(projectUnitPrices, toProj, item.MaterialCode, effectiveAt, unitCost);
                }
            }
        }

        static decimal PickLatestUnitCost(List<(DateTime EffectiveAt, decimal UnitCost)>? list, DateTime at)
        {
            if (list is null || list.Count == 0) return 0m;
            var prior = list
                .Where(p => p.EffectiveAt <= at)
                .OrderByDescending(p => p.EffectiveAt)
                .FirstOrDefault();
            if (prior.UnitCost > 0m) return prior.UnitCost;
            return list.OrderByDescending(p => p.EffectiveAt).First().UnitCost;
        }

        var projectStocktakes = await db.Stocktakes
            .AsNoTracking()
            .Include(s => s.Items)
            .Where(s => s.DeletedAt == null
                        && s.Status == "approved"
                        && !companyIds.Contains(s.WarehouseId)
                        && (!toUtc.HasValue || s.UpdatedAt < toUtc.Value))
            .OrderBy(s => s.UpdatedAt)
            .ToListAsync(ct);

        foreach (var s in projectStocktakes)
        {
            var trimmedProj = s.WarehouseId?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmedProj) || companyIds.Contains(trimmedProj))
                continue;

            if (!string.IsNullOrWhiteSpace(projectCode)
                && !string.Equals(trimmedProj, projectCode.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrWhiteSpace(sourceType)
                && !string.Equals("warehouse", sourceType.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            projects.TryGetValue(trimmedProj, out var projName);
            var effectiveAt = s.UpdatedAt;
            var isOpening = fromUtc.HasValue && effectiveAt < fromUtc.Value;
            var createdBy = string.IsNullOrWhiteSpace(s.CreatedByName) ? null : s.CreatedByName.Trim();

            foreach (var item in s.Items)
            {
                if (item.Diff == 0m || string.IsNullOrWhiteSpace(item.MaterialCode)) continue;

                materials.TryGetValue(item.MaterialCode, out var mat);
                var unitCost = PickLatestUnitCost(
                    projectUnitPrices.GetValueOrDefault((trimmedProj.ToUpperInvariant(), item.MaterialCode.ToUpperInvariant())),
                    effectiveAt);
                if (unitCost <= 0m)
                {
                    unitCost = PickLatestUnitCost(
                        companyFallbackPrices.GetValueOrDefault(item.MaterialCode),
                        effectiveAt);
                }

                var qty = Math.Abs(item.Diff);
                var amount = Math.Round(qty * unitCost, 2, MidpointRounding.AwayFromZero);

                result.Add(new ProjectMovementLine(
                    trimmedProj,
                    projName ?? (string.IsNullOrWhiteSpace(s.WarehouseName) ? trimmedProj : s.WarehouseName.Trim()),
                    mat?.MaterialCode ?? item.MaterialCode.Trim(),
                    mat?.MaterialName ?? item.Name,
                    mat?.Unit ?? "",
                    "warehouse",
                    "Kiểm kê kho dự án",
                    s.VoucherCode,
                    item.Id,
                    effectiveAt,
                    isOpening,
                    IsImport: item.Diff > 0m,
                    IsExport: item.Diff < 0m,
                    qty,
                    amount,
                    SupplierName: null,
                    InvoiceNumber: null,
                    ExportPurpose: null,
                    ExportPurposeLabel: null,
                    createdBy,
                    ApprovedBy: null));
            }
        }

        return result;
    }

    private sealed class CompanyStockAccumulator(
        string warehouseId,
        string warehouseName,
        string materialCode,
        string materialName,
        string unit)
    {
        private decimal _openImportQty;
        private decimal _openImportVal;
        private decimal _openExportQty;
        private decimal _openExportVal;
        private decimal _openUnvaluedExportQty;
        private decimal _importQty;
        private decimal _importVal;
        private decimal _exportQty;

        public void AddImport(bool isOpening, decimal qty, decimal val)
        {
            if (isOpening)
            {
                _openImportQty += qty;
                _openImportVal += val;
            }
            else
            {
                _importQty += qty;
                _importVal += val;
            }
        }

        public void AddExport(bool isOpening, decimal qty, decimal val)
        {
            if (isOpening)
            {
                _openExportQty += qty;
                if (val > 0m)
                    _openExportVal += val;
                else
                    _openUnvaluedExportQty += qty;
            }
            else
            {
                _exportQty += qty;
            }
        }

        public decimal GetCurrentUnitCost(bool isOpening)
        {
            if (isOpening)
                return _openImportQty > 0m && _openImportVal > 0m ? _openImportVal / _openImportQty : 0m;

            var (openQty, openVal) = ComputeOpening();
            var totalQty = openQty + _importQty;
            var totalVal = openVal + _importVal;
            return totalQty > 0m && totalVal > 0m ? totalVal / totalQty : 0m;
        }

        private (decimal OpenQty, decimal OpenVal) ComputeOpening()
        {
            var openQty = _openImportQty - _openExportQty;
            if (openQty <= 0m)
                return (openQty, 0m);

            decimal openVal;
            if (_openUnvaluedExportQty > 0m && _openImportQty > 0m)
            {
                var unvaluedExportVal = (_openImportVal / _openImportQty) * _openUnvaluedExportQty;
                openVal = Math.Max(0m, Math.Round(_openImportVal - _openExportVal - unvaluedExportVal, 2, MidpointRounding.AwayFromZero));
            }
            else
            {
                openVal = Math.Max(0m, Math.Round(_openImportVal - _openExportVal, 2, MidpointRounding.AwayFromZero));
            }

            return (openQty, openVal);
        }

        public WmsAccountingStockRowDto ToRow()
        {
            var (openQty, openVal) = ComputeOpening();

            var totalAvailQty = openQty + _importQty;
            var totalAvailVal = openVal + _importVal;
            var weightedAvg = totalAvailQty > 0m ? totalAvailVal / totalAvailQty : 0m;
            var exportVal = Math.Round(weightedAvg * _exportQty, 2, MidpointRounding.AwayFromZero);
            var closingQty = openQty + _importQty - _exportQty;
            var closingVal = closingQty == 0m
                ? 0m
                : Math.Round(openVal + _importVal - exportVal, 2, MidpointRounding.AwayFromZero);

            return new WmsAccountingStockRowDto(
                warehouseId,
                warehouseName,
                materialCode,
                materialName,
                unit,
                openQty,
                openVal,
                _importQty,
                _importVal,
                _exportQty,
                exportVal,
                closingQty,
                closingVal);
        }
    }

    private sealed record ProjectMovementLine(
        string ProjectCode,
        string ProjectName,
        string MaterialCode,
        string MaterialName,
        string Unit,
        string SourceType,
        string WarehouseName,
        string TicketCode,
        int ItemId,
        DateTime EffectiveAt,
        bool IsOpening,
        bool IsImport,
        bool IsExport,
        decimal Qty,
        decimal Amount,
        string? SupplierName,
        string? InvoiceNumber,
        string? ExportPurpose,
        string? ExportPurposeLabel,
        string? CreatedBy,
        string? ApprovedBy);

    private sealed class CompanyTotalAccumulator(
        string materialCode,
        string materialName,
        string unit)
    {
        public string MaterialName { get; private set; } = materialName;
        public string Unit { get; private set; } = unit;
        public decimal GeneralQty { get; set; }
        public decimal GeneralValue { get; set; }
        public decimal ProjectQty { get; set; }
        public decimal ProjectValue { get; set; }
        public decimal FactoryQty { get; set; }
        public decimal FactoryValue { get; set; }

        public void FillMetadataIfMissing(string name, string unit)
        {
            if (string.IsNullOrWhiteSpace(MaterialName) && !string.IsNullOrWhiteSpace(name))
                MaterialName = name;
            if (string.IsNullOrWhiteSpace(Unit) && !string.IsNullOrWhiteSpace(unit))
                Unit = unit;
        }

        public WmsCompanyTotalRowDto ToRow()
        {
            var gVal = Math.Round(GeneralValue, 2, MidpointRounding.AwayFromZero);
            var pVal = Math.Round(ProjectValue, 2, MidpointRounding.AwayFromZero);
            var fVal = Math.Round(FactoryValue, 2, MidpointRounding.AwayFromZero);
            return new WmsCompanyTotalRowDto(
                materialCode,
                MaterialName,
                Unit,
                GeneralQty,
                gVal,
                ProjectQty,
                pVal,
                FactoryQty,
                fVal,
                GeneralQty + ProjectQty + FactoryQty,
                Math.Round(gVal + pVal + fVal, 2, MidpointRounding.AwayFromZero));
        }
    }

    private sealed class ProjectSummaryAccumulator(
        string projectCode,
        string projectName,
        string materialCode,
        string materialName,
        string unit,
        string sourceType)
    {
        private readonly HashSet<string> _importWarehouses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _exportWarehouses = new(StringComparer.OrdinalIgnoreCase);
        private decimal _openQty;
        private decimal _openVal;
        private decimal _importQty;
        private decimal _importVal;
        private decimal _exportQty;
        private decimal _exportVal;

        public void Add(ProjectMovementLine m)
        {
            if (m.IsOpening)
            {
                if (m.IsImport)
                {
                    _openQty += m.Qty;
                    _openVal += m.Amount;
                }
                if (m.IsExport)
                {
                    _openQty -= m.Qty;
                    _openVal -= m.Amount;
                }
            }
            else
            {
                if (m.IsImport)
                {
                    _importQty += m.Qty;
                    _importVal += m.Amount;
                    if (!string.IsNullOrWhiteSpace(m.WarehouseName))
                        _importWarehouses.Add(m.WarehouseName);
                }
                if (m.IsExport)
                {
                    _exportQty += m.Qty;
                    _exportVal += m.Amount;
                    if (!string.IsNullOrWhiteSpace(m.WarehouseName))
                        _exportWarehouses.Add(m.WarehouseName);
                }
            }
        }

        public WmsProjectXntSummaryRowDto ToRow()
        {
            var closingQty = _openQty + _importQty - _exportQty;
            var closingVal = _openVal + _importVal - _exportVal;

            return new WmsProjectXntSummaryRowDto(
                projectCode,
                projectName,
                materialCode,
                materialName,
                unit,
                sourceType,
                string.Join(", ", _importWarehouses.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                string.Join(", ", _exportWarehouses.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                _openQty,
                _openVal,
                _importQty,
                _importVal,
                _exportQty,
                _exportVal,
                closingQty,
                closingVal);
        }
    }

    private static void WriteStyledHeaders(IXLWorksheet sheet, string[] headers)
    {
        for (var col = 0; col < headers.Length; col++)
        {
            var cell = sheet.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FF");
            cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        }
    }

    private static void WriteTypedRow(IXLWorksheet sheet, int rowIndex, params object?[] values)
    {
        for (var col = 0; col < values.Length; col++)
        {
            var cell = sheet.Cell(rowIndex, col + 1);
            if (values[col] is decimal d)
            {
                cell.Value = d;
                cell.Style.NumberFormat.Format = "#,##0.##";
            }
            else if (values[col] is int i)
            {
                cell.Value = i;
                cell.Style.NumberFormat.Format = "#,##0";
            }
            else
            {
                cell.Value = values[col]?.ToString() ?? "";
            }
        }
    }

    private static byte[] BuildWorkbook(string sheetName, string[] headers, IEnumerable<object?[]> dataRows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(sheetName);
        WriteHeaders(sheet, headers);
        WriteDataRows(sheet, dataRows);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void WriteHeaders(IXLWorksheet sheet, string[] headers)
    {
        for (var col = 0; col < headers.Length; col++)
        {
            sheet.Cell(1, col + 1).Value = headers[col];
            sheet.Cell(1, col + 1).Style.Font.Bold = true;
        }
    }

    private static void WriteDataRows(IXLWorksheet sheet, IEnumerable<object?[]> dataRows)
    {
        var rowIndex = 2;
        foreach (var row in dataRows)
        {
            for (var col = 0; col < row.Length; col++)
                sheet.Cell(rowIndex, col + 1).Value = row[col]?.ToString() ?? "";
            rowIndex++;
        }
    }
}
