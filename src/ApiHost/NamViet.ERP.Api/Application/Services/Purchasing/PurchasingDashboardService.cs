using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface IPurchasingDashboardService
{
    Task<PurchasingDashboardSummaryDto> GetSummaryAsync(
        string? period, DateTime? from, DateTime? to, CancellationToken ct = default);

    Task<PurchasingDashboardChartDto> GetChartAsync(
        string? period, DateTime? from, DateTime? to, CancellationToken ct = default);

    Task<PurchasingActivityPagedResponse> GetActivityAsync(
        string? period,
        DateTime? from,
        DateTime? to,
        Guid? staffId,
        long? cursor,
        int limit,
        CancellationToken ct = default);

    Task<IReadOnlyList<PurchasingActivityActorDto>> GetActivityActorsAsync(
        string? period, DateTime? from, DateTime? to, CancellationToken ct = default);

    Task<FactoryPurchasingSummaryDto> GetFactorySummaryAsync(CancellationToken ct = default);

    Task<IReadOnlyList<FactoryStockItemDto>> GetFactoryStockAsync(
        bool canViewPrices, CancellationToken ct = default);

    Task<IReadOnlyList<FactoryProjectPlanLineDto>> GetFactoryProjectPlanLinesAsync(
        string projectCode, bool canViewPrices, CancellationToken ct = default);

    Task<IReadOnlyList<FactoryProjectPlanLineDto>> GetFactoryProjectPlanLinesAsync(
        string projectCode, bool canViewPrices, string warehouseScope, CancellationToken ct = default);

    Task<FactoryProjectExportsReportDto> GetFactoryProjectExportsAsync(
        string? projectCode,
        string? exportPurpose,
        DateOnly? dateFrom,
        DateOnly? dateTo,
        string? search,
        bool canViewPrices,
        CancellationToken ct = default);

    byte[] BuildFactoryProjectExportsWorkbook(
        FactoryProjectExportsReportDto report,
        bool includePrices);
}

public sealed class PurchasingDashboardService(
    WarehouseDbContext db,
    IdentityDbContext identity,
    IInventoryDomainService? inventory = null,
    IMaterialSortOrderService? materialSortOrder = null) : IPurchasingDashboardService
{
    private IInventoryDomainService Inventory => inventory ?? new InventoryDomainService(db);
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db);
    public async Task<PurchasingDashboardSummaryDto> GetSummaryAsync(
        string? period, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        var (rangeFrom, rangeTo, periodKey) = ResolveRange(period, from, to);

        var planGroups = await db.PurchasePlans.AsNoTracking()
            .Where(p => p.CreatedAt >= rangeFrom && p.CreatedAt < rangeTo)
            .GroupBy(p => p.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var planRows = planGroups
            .Select(g => new StatusCount(g.Status, g.Count))
            .ToList();

        var orderGroups = await db.PurchaseOrders.AsNoTracking()
            .Where(o => o.CreatedAt >= rangeFrom && o.CreatedAt < rangeTo)
            .GroupBy(o => o.DeliveryStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var orderRows = orderGroups
            .Select(g => new StatusCount(g.Status, g.Count))
            .ToList();

        var importGroups = await db.WarehouseTransactions.AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Import
                        && t.CreatedAt >= rangeFrom
                        && t.CreatedAt < rangeTo
                        && (t.PurchasePlanCode != null || (t.ReferenceCode != null && t.ReferenceCode.StartsWith("PO-"))))
            .GroupBy(t => t.ApprovalStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var importRows = importGroups
            .Select(g => new StatusCount(g.Status.ToString(), g.Count))
            .ToList();

        return new PurchasingDashboardSummaryDto(
            BuildMetric(planRows, PlanStatusSpecs),
            BuildMetric(orderRows, OrderStatusSpecs),
            BuildMetric(importRows, ImportStatusSpecs),
            rangeFrom,
            rangeTo,
            periodKey,
            DateTime.UtcNow);
    }

    public async Task<PurchasingDashboardChartDto> GetChartAsync(
        string? period, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        var (rangeFrom, rangeTo, periodKey) = ResolveRange(period, from, to);

        // Production = PO gắn dự án Project; Stock = GeneralWarehouse hoặc không có ProjectCode.
        var rows = await db.PurchaseOrders.AsNoTracking()
            .Where(o => o.CreatedAt >= rangeFrom && o.CreatedAt < rangeTo)
            .Select(o => new
            {
                o.TotalAmount,
                ProjectType = o.Project != null ? (ProjectType?)o.Project.ProjectType : null,
            })
            .ToListAsync(ct);

        decimal productionAmount = 0m;
        decimal stockAmount = 0m;
        var productionCount = 0;
        var stockCount = 0;
        foreach (var row in rows)
        {
            if (row.ProjectType == ProjectType.Project)
            {
                productionAmount += row.TotalAmount;
                productionCount += 1;
            }
            else
            {
                stockAmount += row.TotalAmount;
                stockCount += 1;
            }
        }

        var bars = new List<PurchasingDashboardChartBarDto>();
        if (productionCount > 0)
            bars.Add(new("production", "Lượng mua sản xuất", productionCount, Math.Round(productionAmount, 2)));
        if (stockCount > 0)
            bars.Add(new("stock", "Lượng mua dự trữ", stockCount, Math.Round(stockAmount, 2)));

        return new PurchasingDashboardChartDto(bars, rangeFrom, rangeTo, periodKey, DateTime.UtcNow);
    }

    public async Task<PurchasingActivityPagedResponse> GetActivityAsync(
        string? period,
        DateTime? from,
        DateTime? to,
        Guid? staffId,
        long? cursor,
        int limit,
        CancellationToken ct = default)
    {
        var (rangeFrom, rangeTo, _) = ResolveRange(period, from, to);
        limit = Math.Clamp(limit, 1, 100);

        var q = db.ActivityEvents.AsNoTracking()
            .Where(e => e.Module == ActivityModules.Purchasing
                        && e.OccurredAt >= rangeFrom
                        && e.OccurredAt < rangeTo);

        if (staffId is Guid sid)
            q = q.Where(e => e.ActorUserId == sid);

        if (cursor is long c)
            q = q.Where(e => e.Id < c);

        var rows = await q
            .OrderByDescending(e => e.OccurredAt)
            .ThenByDescending(e => e.Id)
            .Take(limit + 1)
            .ToListAsync(ct);

        var hasMore = rows.Count > limit;
        if (hasMore)
            rows = rows.Take(limit).ToList();

        var items = rows.Select(e => new PurchasingActivityItemDto(
            e.Id,
            e.OccurredAt,
            e.ActorUserId,
            e.ActorName,
            e.Module,
            e.Action,
            e.EntityType,
            e.EntityCode,
            e.Message,
            e.CategoryLabel)).ToList();

        long? nextCursor = hasMore && items.Count > 0 ? items[^1].Id : null;
        return new PurchasingActivityPagedResponse(items, nextCursor, hasMore);
    }

    public async Task<IReadOnlyList<PurchasingActivityActorDto>> GetActivityActorsAsync(
        string? period, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        _ = (period, from, to);

        // ActorUserId on the feed is Identity.users.Id - list those logins.
        return await identity.Users.AsNoTracking()
            .Where(u => u.DeletedAt == null && u.IsActive)
            .OrderBy(u => u.Name)
            .ThenBy(u => u.EmployeeCode)
            .Select(u => new PurchasingActivityActorDto(u.Id, u.Name))
            .ToListAsync(ct);
    }

    public async Task<FactoryPurchasingSummaryDto> GetFactorySummaryAsync(CancellationToken ct = default)
    {
        var factoryWarehouseId = await Inventory.GetFactoryWarehouseIdAsync(ct);

        var totalPoAmount = await db.PurchaseOrders.AsNoTracking()
            .Where(o =>
                o.TargetScope == PurchaseTargetScopes.Factory
                && o.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled
                && (o.ApprovalStatus == PurchaseOrderApprovalStatuses.Approved
                    || o.OrderPlacementStatus == PurchaseOrderPlacementStatuses.Placed))
            .SumAsync(o => (decimal?)o.TotalAmount, ct) ?? 0m;

        var totalImportedValue = await db.WarehouseTransactionItems.AsNoTracking()
            .Where(i =>
                i.Transaction.TransactionType == TransactionType.Import
                && i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                && !i.Transaction.IsDirectProcurement
                && i.Transaction.WarehouseId == factoryWarehouseId)
            .SumAsync(i => (decimal?)(i.Quantity * (i.KgPerUnit != null && i.KgPerUnit > 0 ? i.KgPerUnit.Value : 1m) * i.UnitPrice), ct) ?? 0m;

        var totalPaidAmount = await (
            from p in db.PurchasePayments.AsNoTracking()
            join o in db.PurchaseOrders.AsNoTracking() on p.PoCode equals o.Code
            where o.TargetScope == PurchaseTargetScopes.Factory
                  && p.Status == PurchasePaymentStatuses.Paid
            select (decimal?)p.Amount
        ).SumAsync(ct) ?? 0m;

        var stockRows = await db.WarehouseInventories.AsNoTracking()
            .Where(i => i.WarehouseId == factoryWarehouseId && i.Qty != 0)
            .Select(i => new { i.MaterialCode, i.Qty })
            .ToListAsync(ct);

        var currentStockQty = stockRows.Sum(r => r.Qty);

        // Net approved Factory -> Project outbound minus Project -> Factory returns.
        var allocationTxns = await db.WarehouseTransactions.AsNoTracking()
            .Include(t => t.Items)
            .Where(t =>
                t.ApprovalStatus == ApprovalStatus.Approved
                && (
                    // Factory -> Project (Transfer, Export/DirectIssue, or DirectProcurement Import from factory)
                    (t.TransactionType == TransactionType.Transfer
                     && t.FromWarehouseId == factoryWarehouseId
                     && (t.BeneficiaryProjectCode != null || t.ProjectCode != null))
                    || (t.TransactionType == TransactionType.Export
                        && (t.IsFactoryDirectIssue || t.FromWarehouseId == factoryWarehouseId || t.WarehouseId == factoryWarehouseId)
                        && (t.BeneficiaryProjectCode != null || t.ProjectCode != null))
                    || (t.TransactionType == TransactionType.Import
                        && t.IsDirectProcurement
                        && t.WarehouseId == factoryWarehouseId
                        && (t.BeneficiaryProjectCode != null || t.ProjectCode != null))
                    // Project -> Factory return (Transfer or ExportReturn)
                    || (t.TransactionType == TransactionType.Transfer
                        && t.ToWarehouseId == factoryWarehouseId
                        && (t.ProjectCode != null || t.BeneficiaryProjectCode != null))
                    || (t.TransactionType == TransactionType.ExportReturn
                        && (t.ToWarehouseId == factoryWarehouseId || t.WarehouseId == factoryWarehouseId))
                ))
            .ToListAsync(ct);

        var allMaterialCodes = stockRows.Select(r => r.MaterialCode)
            .Concat(allocationTxns.SelectMany(t => t.Items).Select(i => i.MaterialCode))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var latestPricesMap = await Inventory.GetFactoryLatestImportPricesBatchAsync(allMaterialCodes, ct);

        var currentStockValue = Math.Round(
            stockRows.Sum(r => r.Qty * latestPricesMap.GetValueOrDefault(r.MaterialCode)),
            2);

        decimal allocatedOutbound = 0m;
        decimal allocatedReturned = 0m;
        foreach (var txn in allocationTxns)
        {
            var isReturn =
                (txn.TransactionType == TransactionType.Transfer && txn.ToWarehouseId == factoryWarehouseId)
                || txn.TransactionType == TransactionType.ExportReturn;

            var value = txn.Items.Sum(i =>
            {
                var unitPrice = i.UnitPrice > 0
                    ? i.UnitPrice
                    : latestPricesMap.GetValueOrDefault(i.MaterialCode);
                return i.Quantity * (i.KgPerUnit is > 0m ? i.KgPerUnit.Value : 1m) * unitPrice;
            });

            if (isReturn)
                allocatedReturned += value;
            else
                allocatedOutbound += value;
        }

        return new FactoryPurchasingSummaryDto(
            TotalPoAmount: Math.Round(totalPoAmount, 2),
            TotalImportedValue: Math.Round(totalImportedValue, 2),
            TotalPaidAmount: Math.Round(totalPaidAmount, 2),
            CurrentStockQty: currentStockQty,
            CurrentStockValue: currentStockValue,
            TotalAllocatedToProjectsValue: Math.Round(allocatedOutbound - allocatedReturned, 2));
    }

    public async Task<IReadOnlyList<FactoryStockItemDto>> GetFactoryStockAsync(
        bool canViewPrices, CancellationToken ct = default)
    {
        var factoryWarehouseId = await Inventory.GetFactoryWarehouseIdAsync(ct);

        var stockRows = await (
            from inv in db.WarehouseInventories.AsNoTracking()
            join mat in db.Materials.AsNoTracking() on inv.MaterialCode equals mat.MaterialCode
            where inv.WarehouseId == factoryWarehouseId && inv.Qty > 0
            orderby inv.MaterialCode
            select new
            {
                inv.MaterialCode,
                mat.MaterialName,
                mat.Unit,
                inv.Qty,
            }
        ).ToListAsync(ct);

        if (stockRows.Count == 0)
            return [];

        var codes = stockRows.Select(r => r.MaterialCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var holdingByCode = (await db.InventoryReservations.AsNoTracking()
            .Where(r => r.WarehouseId == factoryWarehouseId
                        && r.Status == ReservationStatus.Holding
                        && codes.Contains(r.MaterialCode))
            .GroupBy(r => r.MaterialCode)
            .Select(g => new { MaterialCode = g.Key, Qty = g.Sum(x => x.ReservedQty) })
            .ToListAsync(ct))
            .ToDictionary(x => x.MaterialCode, x => x.Qty, StringComparer.OrdinalIgnoreCase);

        var latestPricesMap = await Inventory.GetFactoryLatestImportPricesBatchAsync(codes, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);

        var stockItems = stockRows.Select(r =>
        {
            var holding = holdingByCode.GetValueOrDefault(r.MaterialCode);
            var available = Math.Max(0m, r.Qty - holding);
            var rawLatestPrice = latestPricesMap.GetValueOrDefault(r.MaterialCode);
            var maskedLatestPrice = PriceVisibility.Mask(canViewPrices, rawLatestPrice);
            var totalVal = PriceVisibility.Mask(canViewPrices, Math.Round(r.Qty * rawLatestPrice, 2));
            return new FactoryStockItemDto(
                r.MaterialCode,
                r.MaterialName,
                r.Unit,
                r.Qty,
                available,
                maskedLatestPrice,
                totalVal);
        });
        return sortPlan.Sort(stockItems, x => x.MaterialCode);
    }

    public Task<IReadOnlyList<FactoryProjectPlanLineDto>> GetFactoryProjectPlanLinesAsync(
        string projectCode, bool canViewPrices, CancellationToken ct = default) =>
        GetFactoryProjectPlanLinesAsync(projectCode, canViewPrices, "factory", ct);

    public async Task<IReadOnlyList<FactoryProjectPlanLineDto>> GetFactoryProjectPlanLinesAsync(
        string projectCode, bool canViewPrices, string warehouseScope, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode))
            return [];

        var normalizedProject = projectCode.Trim();
        var isGeneralScope = string.Equals(warehouseScope?.Trim(), "general", StringComparison.OrdinalIgnoreCase);
        var factoryWarehouseId = await Inventory.GetFactoryWarehouseIdAsync(ct);
        var generalWarehouseId = await Inventory.GetGeneralWarehouseIdAsync(ct);
        var targetWarehouseId = isGeneralScope ? generalWarehouseId : factoryWarehouseId;

        var lines = await db.PurchasePlanLines.AsNoTracking()
            .Include(l => l.Plan)
            .Where(l =>
                l.Plan.ProjectCode == normalizedProject
                && l.Plan.TargetScope == PurchaseTargetScopes.Project
                && (l.Plan.Kind == PurchasePlanKinds.Plan || l.Plan.Kind == PurchasePlanKinds.Adhoc)
                && (l.Plan.Status == PurchasePlanStatuses.Approved
                    || l.Plan.Status == PurchasePlanStatuses.ActiveLegacy)
                && l.Plan.IsLatestRevision
                && l.LineType == PurchasePlanLineTypes.Material
                && l.MaterialCode != null
                && l.MaterialCode != ""
                && l.Quantity - l.OrderedQty - l.FactoryIssuedQty - l.GeneralIssuedQty > 0)
            .OrderBy(l => l.PlanCode)
            .ThenBy(l => l.LineNo)
            .ToListAsync(ct);

        if (lines.Count == 0)
            return [];

        var codes = lines
            .Select(l => l.MaterialCode!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var actualRows = await db.WarehouseInventories.AsNoTracking()
            .Where(i => (i.WarehouseId == factoryWarehouseId || i.WarehouseId == generalWarehouseId)
                        && codes.Contains(i.MaterialCode))
            .Select(i => new { i.WarehouseId, i.MaterialCode, i.Qty })
            .ToListAsync(ct);

        var holdingRows = await db.InventoryReservations.AsNoTracking()
            .Where(r => (r.WarehouseId == factoryWarehouseId || r.WarehouseId == generalWarehouseId)
                        && r.Status == ReservationStatus.Holding
                        && codes.Contains(r.MaterialCode))
            .GroupBy(r => new { r.WarehouseId, r.MaterialCode })
            .Select(g => new { g.Key.WarehouseId, g.Key.MaterialCode, Qty = g.Sum(x => x.ReservedQty) })
            .ToListAsync(ct);

        decimal GetAvailable(string warehouseId, string matCode)
        {
            var actual = actualRows
                .Where(x => string.Equals(x.WarehouseId, warehouseId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(x.MaterialCode.Trim(), matCode, StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Qty);
            var holding = holdingRows
                .Where(x => string.Equals(x.WarehouseId, warehouseId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(x.MaterialCode.Trim(), matCode, StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Qty);
            return Math.Max(0m, actual - holding);
        }

        var factoryPrices = await Inventory.GetFactoryLatestImportPricesBatchAsync(codes, ct);
        var scopePrices = isGeneralScope
            ? await Inventory.GetGeneralTransferUnitPricesBatchAsync(codes, ct)
            : factoryPrices;
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);

        var planLines = lines.Select(l =>
        {
            var matCode = l.MaterialCode!.Trim();
            var factoryAvailable = GetAvailable(factoryWarehouseId, matCode);
            var scopeAvailable = isGeneralScope ? GetAvailable(generalWarehouseId, matCode) : factoryAvailable;
            var maskedFactoryPrice = PriceVisibility.Mask(canViewPrices, factoryPrices.GetValueOrDefault(matCode));
            var maskedScopePrice = PriceVisibility.Mask(canViewPrices, scopePrices.GetValueOrDefault(matCode));
            return new FactoryProjectPlanLineDto(
                l.Id,
                l.PlanCode,
                l.LineNo,
                matCode,
                l.ProductName,
                l.Unit,
                l.Quantity,
                l.OrderedQty,
                l.FactoryIssuedQty,
                l.RemainingOrderableQty,
                factoryAvailable,
                maskedFactoryPrice,
                l.Plan.Kind ?? PurchasePlanKinds.Plan,
                l.GeneralIssuedQty,
                scopeAvailable,
                maskedScopePrice);
        });
        return sortPlan.Sort(planLines, x => x.MaterialCode);
    }

    public async Task<FactoryProjectExportsReportDto> GetFactoryProjectExportsAsync(
        string? projectCode,
        string? exportPurpose,
        DateOnly? dateFrom,
        DateOnly? dateTo,
        string? search,
        bool canViewPrices,
        CancellationToken ct = default)
    {
        var factoryWarehouseId = await Inventory.GetFactoryWarehouseIdAsync(ct);
        var fromUtc = UtcDateRange.Start(dateFrom);
        var toUtc = UtcDateRange.ExclusiveEnd(dateTo);
        var normalizedPurposeFilter = string.IsNullOrWhiteSpace(exportPurpose)
            ? null
            : FactoryExportPurposes.Normalize(exportPurpose);
        var trimmedProject = string.IsNullOrWhiteSpace(projectCode) ? null : projectCode.Trim();

        var query = db.WarehouseTransactions
            .AsNoTracking()
            .Include(t => t.Items)
                .ThenInclude(i => i.Material)
            .Where(t =>
                t.TransactionType == TransactionType.Transfer
                && t.ApprovalStatus == ApprovalStatus.Approved
                && t.FromWarehouseId == factoryWarehouseId
                && t.BeneficiaryProjectCode != null
                && t.BeneficiaryProjectCode != "");

        if (fromUtc.HasValue)
            query = query.Where(t => (t.ApprovedAt ?? t.CreatedAt) >= fromUtc.Value);
        if (toUtc.HasValue)
            query = query.Where(t => (t.ApprovedAt ?? t.CreatedAt) < toUtc.Value);
        if (trimmedProject is not null)
            query = query.Where(t => t.BeneficiaryProjectCode == trimmedProject);

        var txs = await query.ToListAsync(ct);

        if (!string.IsNullOrWhiteSpace(exportPurpose) && normalizedPurposeFilter is null)
            return new FactoryProjectExportsReportDto([], [], 0m, 0m);

        var projectCodes = txs
            .Select(t => t.BeneficiaryProjectCode!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var projectNames = projectCodes.Count == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : await db.Projects.AsNoTracking()
                .Where(p => projectCodes.Contains(p.ProjectCode))
                .ToDictionaryAsync(p => p.ProjectCode, p => p.ProjectName, StringComparer.OrdinalIgnoreCase, ct);

        var needle = VietnameseTextSearch.Fold(search);

        var rowBuckets = new Dictionary<(string ProjectCode, string MaterialCode, string Purpose), FactoryExportRowAccumulator>();
        var projectBuckets = new Dictionary<string, FactoryExportProjectAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in txs)
        {
            var purpose = FactoryExportPurposes.Normalize(t.ExportPurpose) ?? "";
            if (normalizedPurposeFilter is not null
                && !string.Equals(purpose, normalizedPurposeFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var pCode = t.BeneficiaryProjectCode!.Trim();
            var pName = projectNames.GetValueOrDefault(pCode) ?? pCode;

            foreach (var item in t.Items)
            {
                if (item.Quantity <= 0m || string.IsNullOrWhiteSpace(item.MaterialCode))
                    continue;

                var mCode = item.MaterialCode.Trim();
                var mName = item.MaterialNameSnapshot ?? item.Material?.MaterialName ?? mCode;
                var mUnit = item.UnitSnapshot ?? item.Material?.Unit ?? "";

                if (needle.Length > 0)
                {
                    var match = VietnameseTextSearch.Fold(pCode).Contains(needle, StringComparison.Ordinal)
                        || VietnameseTextSearch.Fold(pName).Contains(needle, StringComparison.Ordinal)
                        || VietnameseTextSearch.Fold(mCode).Contains(needle, StringComparison.Ordinal)
                        || VietnameseTextSearch.Fold(mName).Contains(needle, StringComparison.Ordinal)
                        || VietnameseTextSearch.Fold(t.TicketCode).Contains(needle, StringComparison.Ordinal);
                    if (!match)
                        continue;
                }

                var lineValue = item.Quantity * (item.KgPerUnit is > 0m ? item.KgPerUnit.Value : 1m) * item.UnitPrice;

                var rowKey = (pCode.ToUpperInvariant(), mCode.ToUpperInvariant(), purpose);
                if (!rowBuckets.TryGetValue(rowKey, out var rowAcc))
                {
                    rowAcc = new FactoryExportRowAccumulator(
                        pCode,
                        pName,
                        mCode,
                        mName,
                        mUnit,
                        string.IsNullOrEmpty(purpose) ? null : purpose,
                        FactoryExportPurposes.DisplayLabel(purpose));
                    rowBuckets[rowKey] = rowAcc;
                }
                rowAcc.TotalQty += item.Quantity;
                rowAcc.TotalValue += lineValue;
                rowAcc.Tickets.Add(t.TicketCode);

                if (!projectBuckets.TryGetValue(pCode, out var projAcc))
                {
                    projAcc = new FactoryExportProjectAccumulator(pCode, pName);
                    projectBuckets[pCode] = projAcc;
                }
                projAcc.TotalQty += item.Quantity;
                if (string.Equals(purpose, FactoryExportPurposes.Manufacture, StringComparison.OrdinalIgnoreCase))
                    projAcc.ManufactureQty += item.Quantity;
                else if (string.Equals(purpose, FactoryExportPurposes.Installation, StringComparison.OrdinalIgnoreCase))
                    projAcc.InstallationQty += item.Quantity;
                projAcc.TotalValue += lineValue;
                projAcc.Tickets.Add(t.TicketCode);
            }
        }

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        var rows = rowBuckets.Values
            .Select(acc =>
            {
                var rawVal = Math.Round(acc.TotalValue, 2, MidpointRounding.AwayFromZero);
                var rawUnit = acc.TotalQty > 0m ? Math.Round(rawVal / acc.TotalQty, 2, MidpointRounding.AwayFromZero) : 0m;
                return new FactoryProjectExportRowDto(
                    acc.ProjectCode,
                    acc.ProjectName,
                    acc.MaterialCode,
                    acc.MaterialName,
                    acc.Unit,
                    acc.ExportPurpose,
                    acc.ExportPurposeLabel,
                    acc.TotalQty,
                    PriceVisibility.Mask(canViewPrices, rawUnit),
                    PriceVisibility.Mask(canViewPrices, rawVal),
                    acc.Tickets.Count);
            })
            .OrderBy(r => r.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.MaterialCode, Comparer<string?>.Create((a, b) => sortPlan.CompareCodes(a, b)))
            .ThenBy(r => r.ExportPurpose ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();

        var projects = projectBuckets.Values
            .Select(acc => new FactoryProjectExportProjectSummaryDto(
                acc.ProjectCode,
                acc.ProjectName,
                acc.TotalQty,
                acc.ManufactureQty,
                acc.InstallationQty,
                PriceVisibility.Mask(canViewPrices, Math.Round(acc.TotalValue, 2, MidpointRounding.AwayFromZero)),
                acc.Tickets.Count))
            .OrderBy(p => p.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var grandQty = rows.Sum(r => r.TotalQty);
        var grandVal = PriceVisibility.Mask(canViewPrices, Math.Round(rows.Sum(r => r.TotalValue), 2, MidpointRounding.AwayFromZero));

        return new FactoryProjectExportsReportDto(rows, projects, grandQty, grandVal);
    }

    public byte[] BuildFactoryProjectExportsWorkbook(
        FactoryProjectExportsReportDto report,
        bool includePrices)
    {
        using var workbook = new XLWorkbook();

        var summarySheet = workbook.Worksheets.Add("Tong hop theo du an");
        var summaryHeaders = includePrices
            ? new[] { "Mã dự án", "Tên dự án", "SL Chế tạo", "SL Lắp đặt", "Tổng SL", "Tổng giá trị", "Số phiếu" }
            : new[] { "Mã dự án", "Tên dự án", "SL Chế tạo", "SL Lắp đặt", "Tổng SL", "Số phiếu" };

        WriteExportTable(summarySheet, summaryHeaders, report.Projects.Select(p => includePrices
            ? new object?[] { p.ProjectCode, p.ProjectName, p.ManufactureQty, p.InstallationQty, p.TotalQty, p.TotalValue, p.VoucherCount }
            : new object?[] { p.ProjectCode, p.ProjectName, p.ManufactureQty, p.InstallationQty, p.TotalQty, p.VoucherCount }));

        var detailSheet = workbook.Worksheets.Add("Chi tiet xuat du an");
        var detailHeaders = includePrices
            ? new[] { "Mã dự án", "Tên dự án", "Mã vật tư", "Tên vật tư", "ĐVT", "Mục đích xuất", "Tổng SL", "Đơn giá", "Thành tiền", "Số phiếu" }
            : new[] { "Mã dự án", "Tên dự án", "Mã vật tư", "Tên vật tư", "ĐVT", "Mục đích xuất", "Tổng SL", "Số phiếu" };

        WriteExportTable(detailSheet, detailHeaders, report.Rows.Select(r => includePrices
            ? new object?[] { r.ProjectCode, r.ProjectName, r.MaterialCode, r.MaterialName, r.Unit, r.ExportPurposeLabel ?? "", r.TotalQty, r.UnitPrice, r.TotalValue, r.VoucherCount }
            : new object?[] { r.ProjectCode, r.ProjectName, r.MaterialCode, r.MaterialName, r.Unit, r.ExportPurposeLabel ?? "", r.TotalQty, r.VoucherCount }));

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void WriteExportTable(IXLWorksheet sheet, string[] headers, IEnumerable<object?[]> rows)
    {
        for (var col = 0; col < headers.Length; col++)
        {
            var cell = sheet.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FF");
            cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        }

        var r = 2;
        foreach (var row in rows)
        {
            for (var col = 0; col < row.Length; col++)
            {
                var value = row[col];
                if (value is decimal or double or float or int or long)
                {
                    sheet.Cell(r, col + 1).Value = Convert.ToDecimal(value);
                    sheet.Cell(r, col + 1).Style.NumberFormat.Format = "#,##0.##";
                }
                else
                {
                    sheet.Cell(r, col + 1).Value = value?.ToString() ?? "";
                }
            }
            r++;
        }

        sheet.Columns().AdjustToContents();
    }

    private sealed class FactoryExportRowAccumulator(
        string projectCode,
        string projectName,
        string materialCode,
        string materialName,
        string unit,
        string? exportPurpose,
        string? exportPurposeLabel)
    {
        public string ProjectCode { get; } = projectCode;
        public string ProjectName { get; } = projectName;
        public string MaterialCode { get; } = materialCode;
        public string MaterialName { get; } = materialName;
        public string Unit { get; } = unit;
        public string? ExportPurpose { get; } = exportPurpose;
        public string? ExportPurposeLabel { get; } = exportPurposeLabel;
        public decimal TotalQty { get; set; }
        public decimal TotalValue { get; set; }
        public HashSet<string> Tickets { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FactoryExportProjectAccumulator(string projectCode, string projectName)
    {
        public string ProjectCode { get; } = projectCode;
        public string ProjectName { get; } = projectName;
        public decimal TotalQty { get; set; }
        public decimal ManufactureQty { get; set; }
        public decimal InstallationQty { get; set; }
        public decimal TotalValue { get; set; }
        public HashSet<string> Tickets { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// period: empty=all, week, this_month, 1 (last month), this_year, last_year, custom (requires from/to).
    /// </summary>
    internal static (DateTime From, DateTime To, string Period) ResolveRange(
        string? period, DateTime? from, DateTime? to)
    {
        var now = DateTime.UtcNow;
        var key = (period ?? "all").Trim().ToLowerInvariant();
        if (key is "custom" or "giai_doan")
        {
            if (from is null || to is null)
                throw new ArgumentException("Kỳ 'custom' cần from và to.");
            var f = EnsureUtc(from.Value);
            var t = EnsureUtc(to.Value);
            if (t <= f)
                throw new ArgumentException("to phải sau from.");
            return (f, t, "custom");
        }

        return key switch
        {
            "" or "all" or "tu_truoc" => (DateTime.SpecifyKind(DateTime.MinValue.AddYears(1), DateTimeKind.Utc), now.AddDays(1), "all"),
            "week" or "this_week" => (StartOfWeekUtc(now), now.AddDays(1), "week"),
            "this_month" or "month" => (new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc), now.AddDays(1), "this_month"),
            "1" or "last_month" => LastMonthRange(now),
            "this_year" or "year" => (new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc), now.AddDays(1), "this_year"),
            "last_year" => (
                new DateTime(now.Year - 1, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                "last_year"),
            _ => (DateTime.SpecifyKind(DateTime.MinValue.AddYears(1), DateTimeKind.Utc), now.AddDays(1), "all"),
        };
    }

    private static (DateTime From, DateTime To, string Period) LastMonthRange(DateTime now)
    {
        var firstThis = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        return (firstThis.AddMonths(-1), firstThis, "last_month");
    }

    private static DateTime StartOfWeekUtc(DateTime now)
    {
        // Monday-start week (VN business week).
        var d = now.Date;
        var diff = ((int)d.DayOfWeek + 6) % 7;
        return DateTime.SpecifyKind(d.AddDays(-diff), DateTimeKind.Utc);
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    private readonly record struct StatusCount(string Status, int Count);

    private readonly record struct StatusSpec(string[] Match, string Key, string Label);

    private static readonly StatusSpec[] PlanStatusSpecs =
    [
        new([PurchasePlanStatuses.Draft], "draft", "Nháp"),
        new([PurchasePlanStatuses.PendingL1, PurchasePlanStatuses.PendingL2], "pending", "Chờ duyệt"),
        new([PurchasePlanStatuses.Approved, PurchasePlanStatuses.ActiveLegacy], "approved", "Đã duyệt"),
        new([PurchasePlanStatuses.Rejected], "rejected", "Từ chối"),
        new([PurchasePlanStatuses.Closed], "closed", "Đã đóng"),
    ];

    private static readonly StatusSpec[] OrderStatusSpecs =
    [
        new([PurchaseOrderDeliveryStatuses.None], "none", "Chưa giao"),
        new([PurchaseOrderDeliveryStatuses.Partial], "partial", "Giao 1 phần"),
        new([PurchaseOrderDeliveryStatuses.Complete], "complete", "Đã giao đủ"),
    ];

    private static readonly StatusSpec[] ImportStatusSpecs =
    [
        new([nameof(ApprovalStatus.Draft)], "draft", "Nháp"),
        new([nameof(ApprovalStatus.Pending)], "pending", "Chờ duyệt"),
        new([nameof(ApprovalStatus.Approved)], "approved", "Đã duyệt"),
        new([nameof(ApprovalStatus.Rejected)], "rejected", "Từ chối"),
    ];

    private static PurchasingKpiMetricDto BuildMetric(IReadOnlyList<StatusCount> rows, StatusSpec[] specs)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var key = string.IsNullOrWhiteSpace(row.Status) ? string.Empty : row.Status.Trim();
            counts[key] = counts.GetValueOrDefault(key) + row.Count;
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<PurchasingKpiLineDto>();
        var total = 0;
        foreach (var spec in specs)
        {
            var n = 0;
            foreach (var match in spec.Match)
            {
                n += counts.GetValueOrDefault(match);
                used.Add(match);
            }

            total += n;
            if (n > 0)
                lines.Add(new PurchasingKpiLineDto(spec.Key, spec.Label, n));
        }

        foreach (var (status, n) in counts)
        {
            if (n <= 0 || used.Contains(status))
                continue;
            total += n;
            lines.Add(new PurchasingKpiLineDto(status, status, n));
        }

        return new PurchasingKpiMetricDto(total, lines);
    }
}
