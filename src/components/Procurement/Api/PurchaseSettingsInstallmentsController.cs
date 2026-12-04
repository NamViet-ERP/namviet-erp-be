using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/purchasing/settings/installments")]
[Authorize]
public class PurchaseSettingsInstallmentsController(IPoInstallmentSettingsService service) : ControllerBase
{
    [HttpGet]
    [RequireAnyPermission(
        "purchasing.settings.view",
        "purchasing.settings.update",
        "purchasing.orders.view",
        "purchasing.orders.create",
        "purchasing.orders.update",
        "purchasing.payments.view")]
    public async Task<ActionResult<PoInstallmentSettingsDto>> Get(CancellationToken ct = default) =>
        Ok(await service.GetAsync(ct));

    [HttpPut]
    [RequirePermission("purchasing.settings.update")]
    public async Task<ActionResult<PoInstallmentSettingsDto>> Update(
        [FromBody] UpdatePoInstallmentSettingsRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.UpdateAsync(request, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }
}
