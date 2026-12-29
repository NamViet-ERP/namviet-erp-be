using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/stock")]
[Authorize]
public class StockController(
    WarehouseDbContext db,
    IInventoryDomainService inventory,
    ICurrentUser currentUser,
    IOpeningStockImportService? openingStockService = null,
    IMaterialSortOrderService? materialSortOrder = null) : ControllerBase
{
    private IOpeningStockImportService OpeningStock =>
        openingStockService ?? new OpeningStockImportService(db, inventory, currentUser);

    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db, currentUser);

    [HttpGet("matrix")]
    [RequirePermission("wms.stock.view:all")]
    public async Task<ActionResult<List<StockMatrixRowDto>>> Matrix(CancellationToken ct)
    {
        var canViewPrices = PriceVisibility.CanViewPrices(User);
        var generalWarehouseId = await inventory.GetGeneralWarehouseIdAsync(ct);
        var factoryWarehouseId = await inventory.GetFactoryWarehouseIdAsync(ct);

        var projectInventories = await db.ProjectInventories.AsNoTracking().ToListAsync(ct);
        var warehouseInventories = await db.WarehouseInventories
            .AsNoTracking()
            .Where(i => i.WarehouseId == generalWarehouseId)
            .ToListAsync(ct);
        var factoryInventories = await db.WarehouseInventories
            .AsNoTracking()
            .Where(i => i.WarehouseId == factoryWarehouseId)
            .ToListAsync(ct);

        // HL trên tồn kho: mọi phiếu chưa từ chối (draft/pending/approved).
        // Join tường minh theo TicketCode — tránh LINQ navigation filter làm trống kết quả.
        var defectedRows = await (
            from i in db.PurchaseDefectItems.AsNoTracking()
            join d in db.PurchaseDefects.AsNoTracking() on i.TicketCode equals d.TicketCode
            where d.Status != PurchaseDefectStatuses.Rejected
                  && i.MaterialCode != null
                  && i.MaterialCode != ""
            group i by i.MaterialCode into g
            select new { MaterialCode = g.Key!, Qty = g.Sum(x => x.Quantity) }
        ).ToListAsync(ct);
        var defectedByMaterial = defectedRows.ToDictionary(
            x => x.MaterialCode,
            x => x.Qty,
            StringComparer.OrdinalIgnoreCase);

        var codesWithStock = projectInventories
            .Where(pi =>
                pi.ActualImportQty - pi.ActualExportQty != 0 ||
                pi.ActualExportQty != 0 ||
                pi.PlannedImportQty != 0 ||
                pi.PlannedExportQty != 0 ||
                pi.ReservedQty != 0)
            .Select(pi => pi.MaterialCode)
            .Concat(warehouseInventories.Where(wi => wi.Qty != 0).Select(wi => wi.MaterialCode))
            .Concat(factoryInventories.Where(wi => wi.Qty != 0).Select(wi => wi.MaterialCode))
            .Concat(defectedByMaterial.Keys)
            .ToHashSet(StringComparer.Ordinal);

        var materials = await db.Materials
            .AsNoTracking()
            .Where(m => m.DeletedAt == null && (m.IsActive || codesWithStock.Contains(m.MaterialCode)))
            .OrderBy(m => m.MaterialCode)
            .ToListAsync(ct);

        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => p.DeletedAt == null && p.ProjectType == ProjectType.Project)
            .OrderBy(p => p.ProjectName)
            .ToListAsync(ct);

        var holdingReservations = await db.InventoryReservations
            .AsNoTracking()
            .Where(r => r.WarehouseId == generalWarehouseId && r.Status == ReservationStatus.Holding)
            .GroupBy(r => r.MaterialCode)
            .Select(g => new { MaterialCode = g.Key, Qty = g.Sum(x => x.ReservedQty) })
            .ToDictionaryAsync(x => x.MaterialCode, x => x.Qty, ct);

        var pendingHlHolds = await inventory.ListPendingStockDefectHoldsAsync(ct);
        var pendingHlLookup = new Dictionary<(string Project, string Material), decimal>();
        foreach (var h in pendingHlHolds)
        {
            var key = MatrixKey(h.ProjectCode, h.MaterialCode);
            pendingHlLookup[key] = pendingHlLookup.GetValueOrDefault(key) + h.Quantity;
        }

        decimal PendingHlFor(string projectCode, string materialCode) =>
            pendingHlLookup.GetValueOrDefault(MatrixKey(projectCode, materialCode));

        var projectInventoryLookup = projectInventories.ToDictionary(
            pi => MatrixKey(pi.ProjectCode, pi.MaterialCode));

        var warehouseInventoryLookup = warehouseInventories.ToDictionary(
            wi => wi.MaterialCode,
            wi => wi.Qty,
            StringComparer.OrdinalIgnoreCase);

        var factoryInventoryLookup = factoryInventories
            .GroupBy(wi => wi.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Qty), StringComparer.OrdinalIgnoreCase);

        var factoryLatestByMaterial = await inventory.GetFactoryLatestImportPricesBatchAsync(
            materials.Select(m => m.MaterialCode), ct);

        // WAC (Weighted Average Cost) — IAS 2: phiếu nhập đã duyệt trong 12 tháng theo ngày duyệt
        var wacFrom = DateTime.UtcNow.AddYears(-1);
        var wacByMaterial = await db.WarehouseTransactionItems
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

        var rows = new List<StockMatrixRowDto>();
        foreach (var material in materials)
        {
            var generalActual = warehouseInventoryLookup.GetValueOrDefault(material.MaterialCode);
            var generalReserved = holdingReservations.GetValueOrDefault(material.MaterialCode);
            var generalAvailable = generalActual - generalReserved;

            var projectColumns = projects.Select(p =>
            {
                projectInventoryLookup.TryGetValue(MatrixKey(p.ProjectCode, material.MaterialCode), out var pi);
                return new StockMatrixProjectColumnDto(
                    p.ProjectCode,
                    p.ClientProjectId ?? p.ProjectCode,
                    p.ProjectName,
                    pi?.ActualImportQty - pi?.ActualExportQty ?? 0m,
                    pi?.PlannedImportQty ?? 0m,
                    pi?.PlannedExportQty ?? 0m,
                    PendingHlFor(p.ProjectCode, material.MaterialCode),
                    ActualExportQty: pi?.ActualExportQty ?? 0m);
            }).ToList();

            var factoryQty = factoryInventoryLookup.GetValueOrDefault(material.MaterialCode);
            var rawFactoryLatestPrice = factoryLatestByMaterial.GetValueOrDefault(material.MaterialCode);
            var maskedFactoryLatestPrice = PriceVisibility.Mask(canViewPrices, rawFactoryLatestPrice);
            var factoryValue = PriceVisibility.Mask(canViewPrices, Math.Round(factoryQty * rawFactoryLatestPrice, 2));

            rows.Add(new StockMatrixRowDto(
                material.MaterialCode,
                material.MaterialName,
                material.Unit,
                material.IsActive,
                generalActual,
                generalReserved,
                generalAvailable,
                PriceVisibility.Mask(canViewPrices, wacByMaterial.GetValueOrDefault(material.MaterialCode)),
                defectedByMaterial.GetValueOrDefault(material.MaterialCode),
                projectColumns,
                factoryQty,
                maskedFactoryLatestPrice,
                factoryValue));
        }

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return Ok(sortPlan.Sort(rows, r => r.MaterialCode));
    }

    [HttpGet("warehouse/{warehouseId}")]
    [RequirePermission("wms.stock.view:all")]
    public async Task<ActionResult<List<WarehouseStockItemDto>>> GetWarehouseStock(
        string warehouseId, CancellationToken ct)
    {
        if (!await inventory.IsCompanyWarehouseIdAsync(warehouseId, ct))
            return BadRequest("Chỉ hỗ trợ xem tồn kho công ty (wh-general, wh-factory).");

        var items = await (
            from wi in db.WarehouseInventories.AsNoTracking()
            join m in db.Materials.AsNoTracking() on wi.MaterialCode equals m.MaterialCode
            where wi.WarehouseId == warehouseId && m.DeletedAt == null
            orderby wi.MaterialCode
            select new WarehouseStockItemDto(wi.MaterialCode, m.MaterialName, m.Unit, wi.Qty)
        ).ToListAsync(ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return Ok(sortPlan.Sort(items, x => x.MaterialCode));
    }

    [HttpGet("/api/warehouse/stock/company-availability")]
    [RequireAnyPermission(
        "wms.stock.view:all",
        "wms.transfers.create",
        "purchasing.plans.view",
        "purchasing.plans.create",
        "purchasing.plans.update",
        "purchasing.orders.create",
        "purchasing.estimates.view",
        "purchasing.factory.view")]
    public async Task<ActionResult<List<CompanyStockAvailabilityDto>>> CompanyAvailability(CancellationToken ct)
    {
        var generalId = await inventory.GetGeneralWarehouseIdAsync(ct);
        var factoryId = await inventory.GetFactoryWarehouseIdAsync(ct);

        var stockRows = await db.WarehouseInventories
            .AsNoTracking()
            .Where(i => i.WarehouseId == generalId || i.WarehouseId == factoryId)
            .Select(i => new { i.WarehouseId, i.MaterialCode, i.Qty })
            .ToListAsync(ct);

        if (stockRows.Count == 0)
            return Ok(new List<CompanyStockAvailabilityDto>());

        var holdingRows = await db.InventoryReservations
            .AsNoTracking()
            .Where(r => r.Status == ReservationStatus.Holding
                        && (r.WarehouseId == generalId || r.WarehouseId == factoryId))
            .GroupBy(r => new { r.WarehouseId, r.MaterialCode })
            .Select(g => new { g.Key.WarehouseId, g.Key.MaterialCode, Qty = g.Sum(x => x.ReservedQty) })
            .ToListAsync(ct);

        var holdingLookup = holdingRows.ToDictionary(
            x => (x.WarehouseId.Trim().ToUpperInvariant(), x.MaterialCode.Trim().ToUpperInvariant()),
            x => x.Qty);

        var byMaterial = new Dictionary<string, (string Code, decimal GeneralQty, decimal FactoryQty)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in stockRows)
        {
            if (string.IsNullOrWhiteSpace(row.MaterialCode)) continue;
            var matCode = row.MaterialCode.Trim();
            byMaterial.TryGetValue(matCode, out var cur);
            if (string.IsNullOrWhiteSpace(cur.Code))
                cur.Code = matCode;

            if (string.Equals(row.WarehouseId, generalId, StringComparison.OrdinalIgnoreCase))
                cur.GeneralQty += row.Qty;
            else if (string.Equals(row.WarehouseId, factoryId, StringComparison.OrdinalIgnoreCase))
                cur.FactoryQty += row.Qty;

            byMaterial[matCode] = cur;
        }

        var generalKey = generalId.Trim().ToUpperInvariant();
        var factoryKey = factoryId.Trim().ToUpperInvariant();

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        var result = sortPlan.Sort(
            byMaterial.Values
                .Select(x =>
                {
                    var matKey = x.Code.ToUpperInvariant();
                    var genHold = holdingLookup.GetValueOrDefault((generalKey, matKey));
                    var facHold = holdingLookup.GetValueOrDefault((factoryKey, matKey));
                    return new CompanyStockAvailabilityDto(
                        x.Code,
                        Math.Max(0m, x.GeneralQty - genHold),
                        Math.Max(0m, x.FactoryQty - facHold));
                }),
            x => x.MaterialCode);

        return Ok(result);
    }

    [HttpGet("admin/opening-balance/template")]
    [RequirePermission("wms.stock.view:all")]
    public IActionResult DownloadOpeningBalanceTemplate() =>
        File(
            OpeningStock.DownloadTemplate(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Mau_Nhap_Ton_Kho_Dau_Ky.xlsx");

    [HttpPost("admin/opening-balance/preview")]
    [Authorize(Roles = RolePermissionTemplates.AdminRole)]
    public async Task<ActionResult<OpeningStockPreviewResponseDto>> PreviewOpeningBalance(
        IFormFile file,
        [FromQuery] string? projectCode,
        CancellationToken ct)
    {
        if (!IsAdminUser())
            return Forbid();

        if (file == null || file.Length == 0)
            return BadRequest("Vui lòng chọn file Excel tồn kho đầu kỳ.");

        try
        {
            await using var stream = file.OpenReadStream();
            return Ok(await OpeningStock.PreviewAsync(stream, projectCode, ct));
        }
        catch (OpeningStockValidationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("admin/opening-balance/import-excel")]
    [Authorize(Roles = RolePermissionTemplates.AdminRole)]
    public async Task<ActionResult<OpeningStockImportResultDto>> ImportOpeningBalance(
        IFormFile file,
        [FromQuery] string? projectCode,
        CancellationToken ct)
    {
        if (!IsAdminUser())
            return Forbid();

        if (file == null || file.Length == 0)
            return BadRequest("Vui lòng chọn file Excel tồn kho đầu kỳ.");

        try
        {
            await using var stream = file.OpenReadStream();
            return Ok(await OpeningStock.ImportAsync(stream, projectCode, ct));
        }
        catch (OpeningStockValidationException ex)
        {
            return ex.Errors.Count > 0
                ? BadRequest(new { message = ex.Message, errors = ex.Errors })
                : BadRequest(ex.Message);
        }
    }

    private bool IsAdminUser() =>
        currentUser.IsInRole(RolePermissionTemplates.AdminRole)
        || currentUser.Roles.Any(r => r.Equals(RolePermissionTemplates.AdminRole, StringComparison.OrdinalIgnoreCase))
        || (User != null && (User.IsInRole(RolePermissionTemplates.AdminRole)
            || User.HasClaim("role", RolePermissionTemplates.AdminRole)));

    private static (string Project, string Material) MatrixKey(string projectCode, string materialCode) =>
        (projectCode.ToUpperInvariant(), materialCode.ToUpperInvariant());
}
