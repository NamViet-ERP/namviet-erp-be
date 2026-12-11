using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/suppliers/price-book")]
[Authorize]
public class SupplierPriceBookController(ISupplierPriceBookService service) : ControllerBase
{
    [HttpGet]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<SupplierPriceBookListResponseDto>> List(
        [FromQuery] int? supplierId,
        [FromQuery] int? categoryId,
        [FromQuery] string? search,
        [FromQuery] string? status,
        [FromQuery] bool includeHistory = false,
        CancellationToken ct = default) =>
        Ok(await service.ListAsync(supplierId, categoryId, search, status, includeHistory, ct));

    [HttpGet("history")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<IReadOnlyList<SupplierPriceEntryDto>>> History(
        [FromQuery] int? supplierId,
        [FromQuery] string materialCode,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.HistoryAsync(supplierId, materialCode, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("suggest")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<IReadOnlyList<SupplierPriceEntryDto>>> Suggest(
        [FromQuery] string materialCode,
        [FromQuery] int? supplierId,
        [FromQuery] DateOnly? asOfDate,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.SuggestAsync(materialCode, supplierId, asOfDate, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("latest-purchase")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<LatestPurchaseSuggestionDto>> LatestPurchase(
        [FromQuery] string materialCode,
        [FromQuery] int? supplierId,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.GetLatestPurchaseAsync(materialCode, supplierId, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Create(
        [FromBody] CreateSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.CreateAsync(request, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPut("{id:guid}")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Update(
        Guid id,
        [FromBody] UpdateSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.UpdateAsync(id, request, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPost("{id:guid}/deactivate")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Deactivate(Guid id, CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.DeactivateAsync(id, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPost("{id:guid}/approve")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Approve(Guid id, CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.ApproveAsync(id, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPost("{id:guid}/reject")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Reject(
        Guid id,
        [FromBody] RejectSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.RejectAsync(id, request, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        try
        {
            await service.DeleteAsync(id, ct);
            return NoContent();
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("export")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<IActionResult> Export(
        [FromQuery] int? supplierId,
        [FromQuery] int? categoryId,
        [FromQuery] string? search,
        [FromQuery] string? status,
        [FromQuery] bool includeHistory = false,
        CancellationToken ct = default)
    {
        var bytes = await service.ExportExcelAsync(supplierId, categoryId, search, status, includeHistory, ct);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Bao_Cao_So_Gia_NCC.xlsx");
    }

    [HttpGet("settings")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<SupplierPriceBookSettingsDto>> GetSettings(CancellationToken ct = default) =>
        Ok(await service.GetSettingsAsync(ct));

    [HttpPut("settings")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceBookSettingsDto>> UpdateSettings(
        [FromBody] UpdateSupplierPriceBookSettingsRequest request,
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

    [HttpGet("import-template")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public IActionResult DownloadImportTemplate() =>
        File(
            service.BuildImportTemplate(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Mau_Bang_Gia_NCC.xlsx");

    [HttpPost("import-preview")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    [Consumes("multipart/form-data")]
    public async Task<ActionResult<SupplierPriceImportPreviewResponseDto>> ImportPreview(
        IFormFile? file,
        CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "Vui lòng chọn file Excel (.xlsx)." });

        await using var stream = file.OpenReadStream();
        return Ok(await service.PreviewImportAsync(stream, ct));
    }

    [HttpPost("import-commit")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<ActionResult<SupplierPriceImportCommitResultDto>> ImportCommit(
        [FromBody] SupplierPriceImportCommitRequest request,
        CancellationToken ct = default) =>
        Ok(await service.CommitImportAsync(request, ct));
}
