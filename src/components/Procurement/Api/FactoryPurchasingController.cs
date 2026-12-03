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
    [RequirePermission("purchasing.plans.view")]
    public async Task<ActionResult<FactoryPurchasingSummaryDto>> Summary(CancellationToken ct) =>
        Ok(await dashboard.GetFactorySummaryAsync(ct));

    [HttpGet("stock")]
    [RequireAnyPermission("wms.transfers.view:all", "wms.stock.view:all")]
    public async Task<ActionResult<IReadOnlyList<FactoryStockItemDto>>> Stock(CancellationToken ct) =>
        Ok(await dashboard.GetFactoryStockAsync(PriceVisibility.CanViewPrices(User), ct));

    [HttpGet("project-plan-lines")]
    [RequireAnyPermission("wms.transfers.create", "wms.transfers.view:all", "purchasing.plans.view")]
    public async Task<ActionResult<IReadOnlyList<FactoryProjectPlanLineDto>>> ProjectPlanLines(
        [FromQuery] string? projectCode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectCode))
            return BadRequest("projectCode là bắt buộc.");

        return Ok(await dashboard.GetFactoryProjectPlanLinesAsync(
            projectCode.Trim(), PriceVisibility.CanViewPrices(User), ct));
    }
}
