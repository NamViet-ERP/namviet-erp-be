using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/purchasing/settings/doc-types")]
[Authorize]
public class PurchaseSettingsDocTypesController(IPurchasePaymentDocTypeService docTypes) : ControllerBase
{
    [HttpGet]
    [RequireAnyPermission(
        "purchasing.settings.view",
        "purchasing.settings.update",
        "purchasing.orders.view",
        "purchasing.orders.create",
        "purchasing.orders.update",
        "purchasing.payments.view")]
    public async Task<ActionResult<IReadOnlyList<PurchasePaymentDocTypeDto>>> List(
        [FromQuery] bool activeOnly = false,
        [FromQuery] string? search = null,
        CancellationToken ct = default) =>
        Ok(await docTypes.ListAsync(activeOnly, search, ct));

    [HttpGet("{id:int}")]
    [RequireAnyPermission(
        "purchasing.settings.view",
        "purchasing.settings.update",
        "purchasing.orders.view",
        "purchasing.orders.create",
        "purchasing.orders.update",
        "purchasing.payments.view")]
    public async Task<ActionResult<PurchasePaymentDocTypeDto>> GetById(int id, CancellationToken ct = default)
    {
        var item = await docTypes.GetByIdAsync(id, ct);
        return item is null ? NotFound("Không tìm thấy loại chứng từ.") : Ok(item);
    }

    [HttpPost]
    [RequirePermission("purchasing.settings.update")]
    public async Task<ActionResult<PurchasePaymentDocTypeDto>> Create(
        [FromBody] CreatePurchasePaymentDocTypeRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var created = await docTypes.CreateAsync(request, ct);
            return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPut("{id:int}")]
    [RequirePermission("purchasing.settings.update")]
    public async Task<ActionResult<PurchasePaymentDocTypeDto>> Update(
        int id,
        [FromBody] UpdatePurchasePaymentDocTypeRequest request,
        CancellationToken ct = default)
    {
        try
        {
            var updated = await docTypes.UpdateAsync(id, request, ct);
            return updated is null ? NotFound("Không tìm thấy loại chứng từ.") : Ok(updated);
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpDelete("{id:int}")]
    [RequirePermission("purchasing.settings.update")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct = default)
    {
        try
        {
            var deleted = await docTypes.DeleteAsync(id, ct);
            return deleted ? NoContent() : NotFound("Không tìm thấy loại chứng từ.");
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }
}
