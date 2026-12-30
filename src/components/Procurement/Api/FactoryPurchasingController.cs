using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/purchasing/factory")]
[Authorize]
public class FactoryPurchasingController(IPurchasingDashboardService dashboard) : ControllerBase
{
    [HttpGet("summary")]
    [RequireAnyPermission("purchasing.factory.view", "purchasing.plans.view")]
    public async Task<ActionResult<FactoryPurchasingSummaryDto>> Summary(CancellationToken ct) =>
        Ok(await dashboard.GetFactorySummaryAsync(ct));

    [HttpGet("stock")]
    [RequireAnyPermission("wms.transfers.view:all", "wms.stock.view:all")]
    public async Task<ActionResult<IReadOnlyList<FactoryStockItemDto>>> Stock(CancellationToken ct) =>
        Ok(await dashboard.GetFactoryStockAsync(PriceVisibility.CanViewPrices(User), ct));

    [HttpGet("project-plan-lines")]
    [RequireAnyPermission("wms.transfers.create", "wms.transfers.view:all", "purchasing.factory.view", "purchasing.plans.view")]
    public async Task<ActionResult<IReadOnlyList<FactoryProjectPlanLineDto>>> ProjectPlanLines(
        [FromQuery] string? projectCode,
        [FromQuery] string warehouseScope = "factory",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode))
            return BadRequest("projectCode là bắt buộc.");

        return Ok(await dashboard.GetFactoryProjectPlanLinesAsync(
            projectCode.Trim(), PriceVisibility.CanViewPrices(User), warehouseScope, ct));
    }

    [HttpGet("project-plan-lines/{projectCode}")]
    [RequireAnyPermission("wms.transfers.create", "wms.transfers.view:all", "purchasing.factory.view", "purchasing.plans.view")]
    public async Task<ActionResult<IReadOnlyList<FactoryProjectPlanLineDto>>> ProjectPlanLinesByPath(
        string projectCode,
        [FromQuery] string warehouseScope = "factory",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode))
            return BadRequest("projectCode là bắt buộc.");

        return Ok(await dashboard.GetFactoryProjectPlanLinesAsync(
            projectCode.Trim(), PriceVisibility.CanViewPrices(User), warehouseScope, ct));
    }

    [HttpGet("project-exports")]
    [RequireAnyPermission("purchasing.factory.view", "purchasing.plans.view", "wms.transfers.view:all", "wms.reports.view:all")]
    public async Task<ActionResult<FactoryProjectExportsReportDto>> ProjectExports(
        [FromQuery] string? projectCode = null,
        [FromQuery] string? exportPurpose = null,
        [FromQuery] DateOnly? dateFrom = null,
        [FromQuery] DateOnly? dateTo = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default) =>
        Ok(await dashboard.GetFactoryProjectExportsAsync(
            projectCode, exportPurpose, dateFrom, dateTo, search, PriceVisibility.CanViewPrices(User), ct));

    [HttpGet("project-exports/export")]
    [RequireAnyPermission("purchasing.factory.view", "purchasing.plans.view", "wms.transfers.view:all", "wms.reports.view:all", "wms.reports.export")]
    public async Task<IActionResult> ExportProjectExports(
        [FromQuery] string? projectCode = null,
        [FromQuery] string? exportPurpose = null,
        [FromQuery] DateOnly? dateFrom = null,
        [FromQuery] DateOnly? dateTo = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var includePrices = PriceVisibility.CanViewPrices(User);
        var report = await dashboard.GetFactoryProjectExportsAsync(
            projectCode, exportPurpose, dateFrom, dateTo, search, includePrices, ct);
        var bytes = dashboard.BuildFactoryProjectExportsWorkbook(report, includePrices);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"xuat-kho-vat-tu-phu-du-an-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }
}
