using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Services.Storage;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/purchasing/warranties")]
[Authorize]
public class PurchaseWarrantiesController(
    IPurchaseWarrantyService warranties,
    IFileStorage fileStorage) : ControllerBase
{
    [HttpGet]
    [RequirePermission("purchasing.warranties.view")]
    public async Task<ActionResult<IReadOnlyList<PurchaseWarrantyDto>>> List(
        [FromQuery] string? projectCode,
        [FromQuery] string? materialCode,
        [FromQuery] int? supplierId,
        [FromQuery] string? status,
        [FromQuery] string? search,
        CancellationToken ct)
        => Ok(await warranties.ListAsync(projectCode, materialCode, supplierId, status, search, ct));

    [HttpGet("claims")]
    [RequirePermission("purchasing.warranties.view")]
    public async Task<ActionResult<IReadOnlyList<PurchaseWarrantyClaimListDto>>> ListClaims(
        [FromQuery] string? kind,
        [FromQuery] string? status,
        [FromQuery] string? search,
        CancellationToken ct)
        => Ok(await warranties.ListClaimsAsync(kind, status, search, ct));

    [HttpGet("{id:guid}")]
    [RequirePermission("purchasing.warranties.view")]
    public async Task<ActionResult<PurchaseWarrantyDetailDto>> GetById(Guid id, CancellationToken ct)
    {
        var row = await warranties.GetByIdAsync(id, ct);
        return row is null ? NotFound() : Ok(row);
    }

    [HttpPut("{id:guid}")]
    [RequirePermission("purchasing.warranties.update")]
    public async Task<ActionResult<PurchaseWarrantyDetailDto>> Update(
        Guid id,
        [FromBody] UpdatePurchaseWarrantyRequest request,
        CancellationToken ct)
    {
        try
        {
            var row = await warranties.UpdateAsync(id, request, ct);
            return row is null ? NotFound() : Ok(row);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPost("{id:guid}/claims")]
    [RequirePermission("purchasing.warranties.create")]
    public async Task<ActionResult<PurchaseWarrantyClaimDto>> CreateClaim(
        Guid id,
        [FromBody] CreatePurchaseWarrantyClaimRequest request,
        CancellationToken ct)
    {
        try
        {
            return Ok(await warranties.CreateClaimAsync(id, request, ct));
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPost("claims/{claimId:guid}/submit")]
    [RequirePermission("purchasing.warranties.create")]
    public async Task<ActionResult<PurchaseWarrantyClaimDto>> SubmitClaim(Guid claimId, CancellationToken ct)
    {
        try
        {
            var row = await warranties.SubmitClaimAsync(claimId, ct);
            return row is null ? NotFound() : Ok(row);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPut("claims/{claimId:guid}/progress")]
    [RequirePermission("purchasing.warranties.update")]
    public async Task<ActionResult<PurchaseWarrantyClaimDto>> UpdateClaimProgress(
        Guid claimId,
        [FromBody] UpdatePurchaseWarrantyClaimProgressRequest request,
        CancellationToken ct)
    {
        try
        {
            var row = await warranties.UpdateClaimProgressAsync(claimId, request, ct);
            return row is null ? NotFound() : Ok(row);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPost("claims/{claimId:guid}/close")]
    [RequirePermission("purchasing.warranties.update")]
    public async Task<ActionResult<PurchaseWarrantyClaimDto>> CloseClaim(
        Guid claimId,
        [FromBody] ClosePurchaseWarrantyClaimRequest request,
        CancellationToken ct)
    {
        try
        {
            var row = await warranties.CloseClaimAsync(claimId, request, ct);
            return row is null ? NotFound() : Ok(row);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPost("claims/{claimId:guid}/attachments")]
    [RequireAnyPermission("purchasing.warranties.create", "purchasing.warranties.update")]
    [RequestSizeLimit(16_777_216)]
    public async Task<ActionResult<PurchaseWarrantyClaimAttachmentDto>> UploadClaimAttachment(
        Guid claimId,
        IFormFile? file,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest("Vui lòng chọn tệp đính kèm.");

        try
        {
            await using var stream = file.OpenReadStream();
            var dto = await warranties.UploadClaimAttachmentAsync(
                claimId,
                file.FileName,
                file.ContentType ?? "application/octet-stream",
                file.Length,
                stream,
                ct);
            return dto is null ? NotFound() : Ok(dto);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpGet("claims/{claimId:guid}/attachments/{attachmentId:guid}")]
    [RequirePermission("purchasing.warranties.view")]
    public async Task<IActionResult> DownloadClaimAttachment(
        Guid claimId,
        Guid attachmentId,
        CancellationToken ct)
    {
        var fileInfo = await warranties.GetClaimAttachmentFileAsync(claimId, attachmentId, ct);
        if (fileInfo is null) return NotFound();

        var stored = await fileStorage.OpenReadAsync(fileInfo.Value.StorageKey, ct);
        if (stored is null) return NotFound();
        return File(stored.Stream, stored.ResolveContentType(fileInfo.Value.FileName), fileInfo.Value.FileName);
    }

    [HttpDelete("claims/{claimId:guid}/attachments/{attachmentId:guid}")]
    [RequirePermission("purchasing.warranties.update")]
    public async Task<IActionResult> DeleteClaimAttachment(
        Guid claimId,
        Guid attachmentId,
        CancellationToken ct)
    {
        var deleted = await warranties.DeleteClaimAttachmentAsync(claimId, attachmentId, ct);
        return deleted ? NoContent() : NotFound();
    }

    [HttpGet("supplier-summary/{supplierId:int}")]
    [RequirePermission("purchasing.warranties.view")]
    public async Task<ActionResult<SupplierWarrantySummaryDto>> GetSupplierSummary(
        int supplierId,
        CancellationToken ct)
        => Ok(await warranties.GetSupplierWarrantySummaryAsync(supplierId, ct));

    [HttpPost("sync-from-receipts")]
    [RequirePermission("purchasing.warranties.update")]
    public async Task<ActionResult<SyncPurchaseWarrantiesResult>> SyncFromReceipts(CancellationToken ct)
        => Ok(await warranties.SyncFromReceivedPoLinesAsync(ct));
}
