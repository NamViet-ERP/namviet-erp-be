using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Api.Application.Services.Wms;

public sealed class WmsCatalogQueryService(WarehouseDbContext db) : IWmsCatalogQueryService
{
    public async Task<decimal> GetLatestPriceAsync(string materialCode, CancellationToken ct = default)
    {
        var wac = await GetWeightedAverageCostByMaterialAsync(ct);
        return wac.GetValueOrDefault(materialCode);
    }

    public Task<decimal> GetLatestPriceForSupplierAsync(
        string materialCode, int supplierId, CancellationToken ct = default) =>
        GetLatestPriceAsync(materialCode, ct);

    public async Task<(int totalStock, decimal totalValue)> GetWarehouseTotalsAsync(
        string warehouseId, CancellationToken ct = default)
    {
        var items = await db.WarehouseInventories
            .Where(i => i.WarehouseId == warehouseId)
            .ToListAsync(ct);
        var wacByMaterial = await GetWeightedAverageCostByMaterialAsync(ct);

        var totalStock = (int)items.Sum(i => i.Qty);
        var totalValue = items.Sum(i => i.Qty * wacByMaterial.GetValueOrDefault(i.MaterialCode));
        return (totalStock, totalValue);
    }

    public async Task<Dictionary<string, (int totalStock, decimal totalValue)>> GetWarehouseTotalsBatchAsync(
        IReadOnlyCollection<string> warehouseIds, CancellationToken ct = default)
    {
        if (warehouseIds.Count == 0)
            return new Dictionary<string, (int totalStock, decimal totalValue)>();

        var items = await db.WarehouseInventories
            .AsNoTracking()
            .Where(i => warehouseIds.Contains(i.WarehouseId))
            .GroupBy(i => new { i.WarehouseId, i.MaterialCode })
            .Select(g => new
            {
                g.Key.WarehouseId,
                g.Key.MaterialCode,
                Qty = g.Sum(x => x.Qty),
            })
            .ToListAsync(ct);

        var wacByMaterial = await GetWeightedAverageCostByMaterialAsync(ct);

        return items
            .GroupBy(i => i.WarehouseId)
            .ToDictionary(
                g => g.Key,
                g => (
                    (int)g.Sum(x => x.Qty),
                    g.Sum(x => x.Qty * wacByMaterial.GetValueOrDefault(x.MaterialCode))));
    }

    public async Task<decimal> GetTotalInventoryValueAsync(CancellationToken ct = default)
    {
        var wacByMaterial = await GetWeightedAverageCostByMaterialAsync(ct);
        var qtyByMaterial = await GetCombinedStockQtyByMaterialAsync(ct);

        decimal totalValue = 0m;
        foreach (var (materialCode, qty) in qtyByMaterial)
        {
            if (qty <= 0) continue;
            totalValue += qty * wacByMaterial.GetValueOrDefault(materialCode);
        }

        return totalValue;
    }

    private async Task<Dictionary<string, decimal>> GetCombinedStockQtyByMaterialAsync(CancellationToken ct)
    {
        var projectRows = await db.ProjectInventories
            .AsNoTracking()
            .GroupBy(pi => pi.MaterialCode)
            .Select(g => new
            {
                MaterialCode = g.Key,
                Qty = g.Sum(x => x.ActualImportQty - x.ActualExportQty),
            })
            .ToListAsync(ct);

        var warehouseRows = await db.WarehouseInventories
            .AsNoTracking()
            .GroupBy(i => i.MaterialCode)
            .Select(g => new { MaterialCode = g.Key, Qty = g.Sum(x => x.Qty) })
            .ToListAsync(ct);

        var qtyByMaterial = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in projectRows)
            qtyByMaterial[row.MaterialCode] = qtyByMaterial.GetValueOrDefault(row.MaterialCode) + row.Qty;
        foreach (var row in warehouseRows)
            qtyByMaterial[row.MaterialCode] = qtyByMaterial.GetValueOrDefault(row.MaterialCode) + row.Qty;

        return qtyByMaterial;
    }

    private async Task<Dictionary<string, decimal>> GetWeightedAverageCostByMaterialAsync(CancellationToken ct)
    {
        var wacFrom = DateTime.UtcNow.AddYears(-1);
        return await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i =>
                i.Transaction!.TransactionType == TransactionType.Import
                && i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                && i.Transaction.ApprovedAt != null
                && i.Transaction.ApprovedAt >= wacFrom
                && i.UnitPrice > 0
                && i.Quantity > 0)
            .GroupBy(i => i.MaterialCode)
            .Select(g => new
            {
                MaterialCode = g.Key,
                TotalQty = g.Sum(x => x.Quantity),
                TotalCost = g.Sum(x => x.Quantity * (x.KgPerUnit != null && x.KgPerUnit > 0 ? x.KgPerUnit.Value : 1m) * x.UnitPrice),
            })
            .ToDictionaryAsync(
                x => x.MaterialCode,
                x => x.TotalQty > 0 ? x.TotalCost / x.TotalQty : 0m,
                ct);
    }
}
