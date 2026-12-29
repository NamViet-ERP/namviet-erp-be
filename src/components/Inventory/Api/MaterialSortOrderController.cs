using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/warehouse/settings/material-sort-order")]
[Authorize]
public class MaterialSortOrderController(IMaterialSortOrderService service) : ControllerBase
{
    [HttpGet]
    [Authorize]
    public async Task<ActionResult<MaterialSortOrderSettingsDto>> Get(CancellationToken ct = default) =>
        Ok(await service.GetSettingsAsync(ct));

    [HttpPut]
    [RequireAnyPermission("wms.categories.update", "wms.materials.update")]
    public async Task<ActionResult<MaterialSortOrderSettingsDto>> Update(
        [FromBody] UpdateMaterialSortOrderRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.UpdateSettingsAsync(request, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("scan-prefixes")]
    [RequireAnyPermission(
        "wms.categories.view:all",
        "wms.categories.update",
        "wms.materials.view:all",
        "wms.materials.update")]
    public async Task<ActionResult<IReadOnlyList<MaterialSortOrderPrefixSuggestionDto>>> ScanPrefixes(
        CancellationToken ct = default) =>
        Ok(await service.ScanPrefixesAsync(ct));
}
