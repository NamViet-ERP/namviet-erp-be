using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/purchasing/orders")]
[Authorize]
public class PurchaseOrdersController(
    IPurchaseOrderService orders,
    IFileStorage fileStorage,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null) : ControllerBase
{
    [HttpGet]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<PurchaseOrderPagedResponse>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] int? supplierId = null,
        [FromQuery] string? planCode = null,
        [FromQuery] string? projectCode = null,
        [FromQuery] string? orderPlacementStatus = null,
        [FromQuery] string? deliveryStatus = null,
        [FromQuery] string? paymentStatus = null,
        [FromQuery] bool? paymentWarning = null,
        [FromQuery] string? search = null,
        [FromQuery] string? targetScope = null,
        [FromQuery] string? approvalStatus = null,
        CancellationToken ct = default) =>
        Ok(await orders.ListAsync(
            page, pageSize, supplierId, planCode, projectCode,
            orderPlacementStatus, deliveryStatus, paymentStatus, paymentWarning, search, targetScope, approvalStatus, ct));

    [HttpGet("{code}")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> GetByCode(string code, CancellationToken ct)
    {
        var item = await orders.GetByCodeAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost]
    [RequirePermission("purchasing.orders.create")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Create(
        [FromBody] CreatePurchaseOrderRequest request, CancellationToken ct)
    {
        var created = await orders.CreateAsync(request, ct);
        return CreatedAtAction(nameof(GetByCode), new { code = created.Code }, created);
    }

    [HttpPut("{code}")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Update(
        string code, [FromBody] UpdatePurchaseOrderRequest request, CancellationToken ct)
    {
        var updated = await orders.UpdateAsync(code, request, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpPost("{code}/submit")]
    [RequirePermission("purchasing.orders.submit")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Submit(string code, CancellationToken ct)
    {
        var item = await orders.SubmitAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/approve-l1")]
    [RequirePermission("purchasing.orders.approve_l1")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> ApproveL1(string code, CancellationToken ct)
    {
        var item = await orders.ApproveL1Async(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/approve-l2")]
    [RequirePermission("purchasing.orders.approve_l2")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> ApproveL2(string code, CancellationToken ct)
    {
        var item = await orders.ApproveL2Async(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/reject")]
    [RequirePermission("purchasing.orders.reject")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Reject(
        string code, [FromBody] RejectPurchaseOrderRequest? request, CancellationToken ct)
    {
        var item = await orders.RejectAsync(code, request?.Reason, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/approve")]
    [RequirePermission("purchasing.orders.approve")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Approve(string code, CancellationToken ct)
    {
        var item = await orders.ApproveAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/unapprove")]
    [RequirePermission("purchasing.orders.unapprove")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Unapprove(string code, CancellationToken ct)
    {
        var item = await orders.UnapproveAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/place")]
    [RequirePermission("purchasing.orders.place")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Place(string code, CancellationToken ct)
    {
        var item = await orders.PlaceAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/cancel")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> Cancel(
        string code, [FromBody] CancelPurchaseOrderRequest? request, CancellationToken ct)
    {
        var item = await orders.CancelAsync(code, request?.Reason, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/accept-services")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<ActionResult<PurchaseOrderDetailDto>> AcceptServices(
        string code, [FromBody] AcceptServicesRequest request, CancellationToken ct)
    {
        var item = await orders.AcceptServicesAsync(code, request, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpGet("{code}/revisions")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<IReadOnlyList<PurchaseOrderRevisionDto>>> ListRevisions(
        string code, CancellationToken ct)
    {
        var items = await orders.ListRevisionsAsync(code, ct);
        return items is null ? NotFound() : Ok(items);
    }

    [HttpPost("{code}/revisions")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<ActionResult<PurchaseOrderRevisionDto>> CreateRevision(
        string code, [FromBody] CreatePurchaseOrderRevisionRequest? request, CancellationToken ct)
    {
        var dto = await orders.CreateRevisionAsync(code, request, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPut("{code}/revisions/{revisionId:int}")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<ActionResult<PurchaseOrderRevisionDto>> UpdateRevision(
        string code, int revisionId, [FromBody] UpdatePurchaseOrderRevisionRequest request, CancellationToken ct)
    {
        var dto = await orders.UpdateRevisionAsync(code, revisionId, request, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/submit")]
    [RequirePermission("purchasing.orders.submit")]
    public async Task<ActionResult<PurchaseOrderRevisionDto>> SubmitRevision(
        string code, int revisionId, CancellationToken ct)
    {
        var dto = await orders.SubmitRevisionAsync(code, revisionId, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/approve-l1")]
    [RequirePermission("purchasing.orders.approve_l1")]
    public async Task<ActionResult<PurchaseOrderRevisionDto>> ApproveRevisionL1(
        string code, int revisionId, CancellationToken ct)
    {
        var dto = await orders.ApproveRevisionL1Async(code, revisionId, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/approve-l2")]
    [RequirePermission("purchasing.orders.approve_l2")]
    public async Task<ActionResult<PurchaseOrderRevisionDto>> ApproveRevisionL2(
        string code, int revisionId, CancellationToken ct)
    {
        var dto = await orders.ApproveRevisionL2Async(code, revisionId, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/reject")]
    [RequirePermission("purchasing.orders.reject")]
    public async Task<ActionResult<PurchaseOrderRevisionDto>> RejectRevision(
        string code, int revisionId, [FromBody] RejectPurchaseOrderRevisionRequest? request, CancellationToken ct)
    {
        var dto = await orders.RejectRevisionAsync(code, revisionId, request?.Reason, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpDelete("{code}/revisions/{revisionId:int}")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<IActionResult> DeleteRevision(
        string code, int revisionId, CancellationToken ct)
    {
        var ok = await orders.DeleteRevisionAsync(code, revisionId, ct);
        return ok ? NoContent() : NotFound();
    }

    [HttpGet("{code}/attachments")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<IReadOnlyList<PurchaseOrderAttachmentDto>>> ListAttachments(
        string code, CancellationToken ct)
    {
        var items = await orders.ListAttachmentsAsync(code, ct);
        return items is null ? NotFound() : Ok(items);
    }

    [HttpPost("{code}/attachments")]
    [RequirePermission("purchasing.orders.update")]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<ActionResult<PurchaseOrderAttachmentDto>> UploadAttachment(
        string code,
        IFormFile file,
        [FromForm] string docType = "other",
        CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
            return BadRequest("File trống.");

        await using var stream = file.OpenReadStream();
        var dto = await orders.UploadAttachmentAsync(
            code,
            docType,
            file.FileName,
            file.ContentType ?? "application/octet-stream",
            stream,
            ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpGet("{code}/attachments/{id:guid}/download")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<IActionResult> DownloadAttachment(string code, Guid id, CancellationToken ct)
    {
        var dto = await orders.GetAttachmentAsync(code, id, ct);
        if (dto is null)
            return NotFound("Không tìm thấy hồ sơ đính kèm.");

        var stored = await fileStorage.OpenReadAsync(dto.StorageKey, ct);
        if (stored is null)
            return NotFound("Tệp đính kèm không còn tồn tại trên máy chủ lưu trữ (có thể do máy chủ khởi động lại làm mất file lưu tạm). Vui lòng tải lại hồ sơ.");

        return File(stored.Stream, stored.ResolveContentType(dto.FileName), dto.FileName);
    }

    [HttpDelete("{code}/attachments/{id:guid}")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<IActionResult> DeleteAttachment(string code, Guid id, CancellationToken ct)
    {
        var ok = await orders.DeleteAttachmentAsync(code, id, ct);
        return ok ? NoContent() : NotFound();
    }

    [HttpGet("{code}/comments")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<IReadOnlyList<PurchaseOrderCommentDto>>> ListComments(
        string code, CancellationToken ct)
    {
        var items = await orders.ListCommentsAsync(code, ct);
        return items is null ? NotFound() : Ok(items);
    }

    [HttpPost("{code}/comments")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<PurchaseOrderCommentDto>> CreateComment(
        string code, [FromBody] CreatePurchaseOrderCommentRequest request, CancellationToken ct)
    {
        try
        {
            var dto = await orders.CreateCommentAsync(code, request, ct);
            return dto is null ? NotFound() : Ok(dto);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPut("{code}/comments/{id:guid}")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<PurchaseOrderCommentDto>> UpdateComment(
        string code, Guid id, [FromBody] UpdatePurchaseOrderCommentRequest request, CancellationToken ct)
    {
        try
        {
            var dto = await orders.UpdateCommentAsync(code, id, request, ct);
            return dto is null ? NotFound() : Ok(dto);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpDelete("{code}/comments/{id:guid}")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<IActionResult> DeleteComment(string code, Guid id, CancellationToken ct)
    {
        try
        {
            var ok = await orders.DeleteCommentAsync(code, id, ct);
            return ok ? NoContent() : NotFound();
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
    }

    [HttpGet("{code}/installments/{stageNumber:int}/documents")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<ActionResult<IReadOnlyList<PurchaseOrderInstallmentDocumentDto>>> ListInstallmentDocuments(
        string code, int stageNumber, CancellationToken ct)
    {
        var items = await orders.ListInstallmentDocumentsAsync(code, stageNumber, ct);
        return items is null ? NotFound() : Ok(items);
    }

    [HttpPut("{code}/installments/{stageNumber:int}/documents")]
    [RequirePermission("purchasing.orders.update")]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<ActionResult<PurchaseOrderInstallmentDocumentDto>> UploadInstallmentDocument(
        string code,
        int stageNumber,
        IFormFile file,
        [FromForm] string docType,
        CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
            return BadRequest("File trống.");

        await using var stream = file.OpenReadStream();
        var dto = await orders.UploadInstallmentDocumentAsync(
            code,
            stageNumber,
            docType,
            file.FileName,
            file.ContentType ?? "application/octet-stream",
            stream,
            ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpGet("{code}/installments/{stageNumber:int}/documents/{documentId:int}/download")]
    [RequirePermission("purchasing.orders.view")]
    public async Task<IActionResult> DownloadInstallmentDocument(
        string code, int stageNumber, int documentId, CancellationToken ct)
    {
        var dto = await orders.GetInstallmentDocumentAsync(code, stageNumber, documentId, ct);
        if (dto is null) return NotFound();

        var stored = await fileStorage.OpenReadAsync(dto.StoragePath, ct);
        if (stored is null) return NotFound();
        return File(stored.Stream, stored.ResolveContentType(dto.FileName), dto.FileName);
    }

    [HttpDelete("{code}/installments/{stageNumber:int}/documents/{documentId:int}")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<IActionResult> DeleteInstallmentDocument(
        string code, int stageNumber, int documentId, CancellationToken ct)
    {
        var ok = await orders.DeleteInstallmentDocumentAsync(code, stageNumber, documentId, ct);
        return ok ? NoContent() : NotFound();
    }

    [HttpPost("{code}/installments/{stageNumber:int}/complete")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<ActionResult<PurchaseOrderInstallmentDto>> CompleteInstallment(
        string code, int stageNumber, CancellationToken ct)
    {
        var dto = await orders.CompleteInstallmentAsync(code, stageNumber, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpDelete("clear-all")]
    [RequirePermission("purchasing.orders.update")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();
        ArgumentNullException.ThrowIfNull(db);

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var allPos = await db.PurchaseOrders
            .IgnoreQueryFilters()
            .Where(po => po.DeletedAt == null)
            .ToListAsync(ct);

        if (allPos.Count == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Danh sách đơn mua hàng hiện tại đang trống."));

        var importPoCodes = (await db.WarehouseTransactions
            .IgnoreQueryFilters()
            .Where(t => t.DeletedAt == null && t.TransactionType == TransactionType.Import && t.ReferenceCode != null)
            .Select(t => t.ReferenceCode!)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var paymentPoCodes = (await db.PurchasePayments
            .IgnoreQueryFilters()
            .Where(p => p.DeletedAt == null)
            .Select(p => p.PoCode)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var contractPoCodes = (await db.PurchaseContracts
            .IgnoreQueryFilters()
            .Where(c => c.DeletedAt == null && c.PoCode != null)
            .Select(c => c.PoCode!)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var deletable = new List<PurchaseOrder>();
        var skippedCount = 0;

        foreach (var po in allPos)
        {
            var isDeletableStatus = string.Equals(po.ApprovalStatus, PurchaseOrderApprovalStatuses.Draft, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(po.ApprovalStatus, PurchaseOrderApprovalStatuses.Rejected, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(po.ApprovalStatus, PurchaseOrderApprovalStatuses.Cancelled, StringComparison.OrdinalIgnoreCase);
            var isUntouched = string.Equals(po.DeliveryStatus, PurchaseOrderDeliveryStatuses.None, StringComparison.OrdinalIgnoreCase)
                              && string.Equals(po.PaymentStatus, PurchaseOrderPaymentStatuses.Unpaid, StringComparison.OrdinalIgnoreCase);
            var hasNoLinks = !importPoCodes.Contains(po.Code)
                             && !paymentPoCodes.Contains(po.Code)
                             && !contractPoCodes.Contains(po.Code);

            if (isDeletableStatus && isUntouched && hasNoLinks)
                deletable.Add(po);
            else
                skippedCount++;
        }

        if (deletable.Count > 0)
        {
            var poCodes = deletable.Select(p => p.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var items = await db.PurchaseOrderItems
                .Where(i => poCodes.Contains(i.PoCode))
                .ToListAsync(ct);
            if (items.Count > 0)
                db.PurchaseOrderItems.RemoveRange(items);

            var attachments = await db.PurchaseOrderAttachments
                .Where(a => poCodes.Contains(a.PoCode))
                .ToListAsync(ct);
            if (attachments.Count > 0)
                db.PurchaseOrderAttachments.RemoveRange(attachments);

            var comments = await db.PurchaseOrderComments
                .IgnoreQueryFilters()
                .Where(c => poCodes.Contains(c.PoCode))
                .ToListAsync(ct);
            if (comments.Count > 0)
                db.PurchaseOrderComments.RemoveRange(comments);

            var installments = await db.PurchaseOrderInstallments
                .Where(inst => poCodes.Contains(inst.PoCode))
                .ToListAsync(ct);
            if (installments.Count > 0)
            {
                var instIds = installments.Select(i => i.Id).ToHashSet();
                var instDocs = await db.PurchaseOrderInstallmentDocuments
                    .Where(d => instIds.Contains(d.InstallmentId))
                    .ToListAsync(ct);
                if (instDocs.Count > 0)
                    db.PurchaseOrderInstallmentDocuments.RemoveRange(instDocs);
                db.PurchaseOrderInstallments.RemoveRange(installments);
            }

            db.PurchaseOrders.RemoveRange(deletable);
            await db.SaveChangesAsync(ct);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);

        var hardDeleted = deletable.Count;
        var total = hardDeleted + skippedCount;
        return Ok(new AdminClearResultDto(total, hardDeleted, skippedCount,
            $"Đã xóa {hardDeleted} đơn mua hàng nháp/hủy (giữ lại {skippedCount} đơn đang hoạt động/đã nhận/đã thanh toán)."));
    }

    private static string GuessContentType(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".pdf" => "application/pdf",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".rtf" => "application/rtf",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".xlsm" => "application/vnd.ms-excel.sheet.macroEnabled.12",
            ".xlsb" => "application/vnd.ms-excel.sheet.binary.macroEnabled.12",
            ".csv" => "text/csv",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".txt" => "text/plain",
            _ => "application/octet-stream",
        };
    }
}
