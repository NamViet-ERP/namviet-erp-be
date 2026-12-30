using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/imports")]
[Authorize]
public class ImportsController(
    IImportApplicationService imports,
    IImportExcelService importExcel,
    IWmsVoucherExcelExportService voucherExport,
    IValidator<CreateImportDto> createValidator,
    IFileStorage fileStorage,
    ProjectWarehouseAccessService projectAccess,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null) : ControllerBase
{
    [HttpGet]
    [RequirePermission("wms.imports.view:all")]
    public async Task<ActionResult<List<ImportDto>>> List(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        CancellationToken ct)
    {
        var rows = await imports.ListAsync(dateFrom, dateTo, ct);
        var scoped = projectAccess is null ? null : await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
        if (scoped is not null)
            rows = rows.Where(r => string.IsNullOrWhiteSpace(r.Project) || scoped.Contains(r.Project)).ToList();
        return Ok(rows.Select(MaskImportPrices).ToList());
    }

    [HttpGet("{id}")]
    [RequirePermission("wms.imports.view:all")]
    public async Task<ActionResult<ImportDto>> GetById(string id, CancellationToken ct)
    {
        var item = await imports.GetByIdAsync(id, ct);
        if (item is null) return NotFound();
        if (projectAccess is not null && !string.IsNullOrWhiteSpace(item.Project))
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(item.Project, ct);
            }
            catch (ForbiddenException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }
        }
        return Ok(MaskImportPrices(item));
    }

    [HttpPost]
    [RequirePermission("wms.imports.create")]
    public async Task<ActionResult<ImportDto>> Create([FromBody] CreateImportDto dto, CancellationToken ct)
    {
        var validation = await createValidator.ValidateAsync(dto, ct);
        if (!validation.IsValid)
            return BadRequest(string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
        try
        {
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(dto.Project))
                await projectAccess.EnsureCanOperateOnProjectAsync(dto.Project, ct);
            return Ok(MaskImportPrices(await imports.CreateAsync(dto, ct)));
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
    }

    [HttpPut("{id}")]
    [RequirePermission("wms.imports.update")]
    public async Task<ActionResult<ImportDto>> Update(string id, [FromBody] CreateImportDto dto, CancellationToken ct)
    {
        var validation = await createValidator.ValidateAsync(dto, ct);
        if (!validation.IsValid)
            return BadRequest(string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
        try
        {
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(dto.Project))
                await projectAccess.EnsureCanOperateOnProjectAsync(dto.Project, ct);
            return await WmsVoucherControllerResponses.ExecuteAsync(
                async () =>
                {
                    var updated = await imports.UpdateAsync(id, dto, ct);
                    return updated is null ? null : MaskImportPrices(updated);
                },
                ct);
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
    }

    [HttpGet("export")]
    [RequirePermission("wms.imports.view:all")]
    public async Task<IActionResult> ExportExcel(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        [FromQuery] bool? isInvoiced = null,
        CancellationToken ct = default)
    {
        var isUnsupportedStatusFilter = !string.IsNullOrWhiteSpace(status)
            && !string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(status.Trim(), "approved", StringComparison.OrdinalIgnoreCase);

        List<ImportDto> items;
        if (isUnsupportedStatusFilter)
        {
            items = [];
        }
        else
        {
            var approvedRows = (await imports.ListApprovedForExportAsync(dateFrom, dateTo, ct)).ToList();
            var scoped = projectAccess is null ? null : await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
            if (scoped is not null)
                approvedRows = approvedRows.Where(r => string.IsNullOrWhiteSpace(r.Project) || scoped.Contains(r.Project)).ToList();

            var maskedRows = approvedRows
                .Select(MaskImportPrices)
                .ToList();
            items = WmsVoucherExportFilters.FilterRows(
                maskedRows,
                status: null,
                search,
                row => row.Status,
                row => row.VoucherCode,
                row => row.Supplier,
                row => row.ReferenceCode,
                row => row.InvoiceNumber,
                row => row.DnttNumber,
                row => row.Project);

            if (isInvoiced.HasValue)
                items = items.Where(r => r.IsInvoiced == isInvoiced.Value).ToList();
        }

        var bytes = voucherExport.BuildImportWorkbook(items, includePrices: CanViewPrices);
        var fileName = $"phieu-nhap-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx";
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    [HttpGet("from-po/{poCode}/preview")]
    [RequirePermission("wms.imports.create")]
    public async Task<ActionResult<PoImportPreviewDto>> PreviewFromPurchaseOrder(
        string poCode,
        [FromQuery] string? excludeTicketCode,
        CancellationToken ct)
    {
        try
        {
            var preview = await imports.PreviewImportFromPurchaseOrderAsync(poCode, excludeTicketCode, ct);
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(preview.ProjectCode))
                await projectAccess.EnsureCanOperateOnProjectAsync(preview.ProjectCode, ct);
            return Ok(MaskPoImportPrices(preview));
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPost("from-po/{poCode}")]
    [RequirePermission("wms.imports.create")]
    public async Task<ActionResult<ImportDto>> CreateFromPurchaseOrder(
        string poCode,
        [FromBody] CreateImportFromPoRequest? request,
        [FromQuery] bool isDirectProcurement = false,
        CancellationToken ct = default)
    {
        try
        {
            var preview = await imports.PreviewImportFromPurchaseOrderAsync(poCode, ct: ct);
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(preview.ProjectCode))
                await projectAccess.EnsureCanOperateOnProjectAsync(preview.ProjectCode, ct);
            var effective = (request ?? new CreateImportFromPoRequest()) with
            {
                IsDirectProcurement = isDirectProcurement || (request?.IsDirectProcurement ?? false),
                IssueFromGeneralWarehouse = request?.IssueFromGeneralWarehouse ?? false,
            };
            var created = await imports.CreateDraftFromPurchaseOrderAsync(poCode, effective, ct);
            return Ok(MaskImportPrices(created));
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    private bool CanViewPrices => User is not null
        ? PriceVisibility.CanViewPrices(User)
        : (currentUser is not null && PriceVisibility.CanViewPrices(currentUser));

    private bool HasCallerIdentity() =>
        currentUser is not null || User is not null;

    private bool HasPermissionOrAdmin(string permission) =>
        AdminRoleCheck.IsAdmin(currentUser, User)
        || (currentUser?.HasPermission(permission) ?? false)
        || (User?.HasClaim(PermissionCatalog.ClaimType, permission) ?? false);

    private Task<ActionResult?> EnsureDirectProcurementOrImportPermissionAsync(
        string id,
        string importPermission,
        string exportPermission,
        CancellationToken ct) =>
        EnsureDirectProcurementOrImportPermissionsAsync(
            id, [importPermission], [exportPermission], ct);

    private async Task<ActionResult?> EnsureDirectProcurementOrImportPermissionsAsync(
        string id,
        IReadOnlyList<string> importPermissions,
        IReadOnlyList<string> exportPermissions,
        CancellationToken ct)
    {
        if (!HasCallerIdentity())
            return null;

        if (importPermissions.Any(HasPermissionOrAdmin))
            return null;

        if (!exportPermissions.Any(HasPermissionOrAdmin))
            return Forbid();

        var existing = await imports.GetByIdAsync(id, ct);
        if (existing is null || existing.IsDirectProcurement != true)
            return Forbid();

        return null;
    }

    private PoImportPreviewDto MaskPoImportPrices(PoImportPreviewDto preview)
    {
        // Prices stripped on FE too; BE hides when claim missing (Admin has all via catalog).
        if (CanViewPrices)
            return preview;

        return preview with
        {
            Lines = preview.Lines
                .Select(l => l with { UnitPrice = 0m, VatPercent = 0m })
                .ToList(),
        };
    }

    private ImportDto MaskImportPrices(ImportDto dto)
    {
        if (CanViewPrices)
            return dto;

        var maskedItems = dto.Items
            .Select(i => i with { UnitPrice = 0m, VatPercent = 0m, VatAmount = 0m, TotalAfterVat = 0m })
            .ToList();
        return dto with
        {
            TotalValue = 0m,
            VatAmount = 0m,
            TotalAfterVat = 0m,
            Items = maskedItems,
        };
    }

    [HttpPost("{id}/approve")]
    [RequireAnyPermission("wms.imports.approve", "wms.exports.approve")]
    [ProducesResponseType(typeof(ImportDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ImportBudgetExceededDto), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ImportDto>> Approve(
        string id,
        [FromBody] ApproveImportRequest? request,
        CancellationToken ct)
    {
        var authResult = await EnsureDirectProcurementOrImportPermissionAsync(
            id, "wms.imports.approve", "wms.exports.approve", ct);
        if (authResult is not null)
            return authResult;

        var existing = await imports.GetByIdAsync(id, ct);
        if (existing is null)
            return NotFound();

        try
        {
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(existing.Project))
                await projectAccess.EnsureCanOperateOnProjectAsync(existing.Project, ct);

            var item = await imports.ApproveAsync(id, request, ct);
            return item is null ? NotFound() : Ok(MaskImportPrices(item));
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (ImportBudgetExceededException ex)
        {
            return Conflict(new ImportBudgetExceededDto(
                "IMPORT_BUDGET_EXCEEDED",
                ex.Message,
                ex.ProjectCode,
                ex.MaterialBudget,
                ex.ApprovedImportValue,
                ex.ImportValue,
                ex.OverflowAmount));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (PurchasingConflictException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (StocktakeFreezeConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPut("{id}/invoice")]
    [RequireAnyPermission("wms.imports.invoice", "wms.imports.invoice_confirm")]
    public async Task<ActionResult<ImportDto>> UpdateInvoice(
        string id,
        [FromBody] UpdateImportInvoiceRequest request,
        CancellationToken ct)
    {
        var existing = await imports.GetByIdAsync(id, ct);
        if (existing is null)
            return NotFound();

        var targetIsInvoiced = request.IsInvoiced ?? existing.IsInvoiced;
        var rawNextNumber = request.InvoiceNumber;
        var rawNextDate = request.InvoiceDate;
        var rawNextDntt = request.DnttNumber;

        if (HasCallerIdentity())
        {
            var canEditNumber = HasPermissionOrAdmin("wms.imports.invoice");
            var canConfirm = HasPermissionOrAdmin("wms.imports.invoice_confirm");
            if (!canEditNumber && !canConfirm)
                return Forbid();

            rawNextNumber = (!canEditNumber && request.InvoiceNumber is null)
                ? existing.InvoiceNumber
                : request.InvoiceNumber;
            rawNextDate = (!canEditNumber && request.InvoiceDate is null)
                ? existing.InvoiceDate
                : request.InvoiceDate;
            rawNextDntt = (!canEditNumber && request.DnttNumber is null)
                ? existing.DnttNumber
                : request.DnttNumber;

            var normalizedCurrentNumber = string.IsNullOrWhiteSpace(existing.InvoiceNumber)
                ? null
                : existing.InvoiceNumber.Trim();
            var normalizedNextNumber = string.IsNullOrWhiteSpace(rawNextNumber)
                ? null
                : rawNextNumber.Trim();
            var invoiceNumberChanged = !string.Equals(normalizedNextNumber, normalizedCurrentNumber, StringComparison.Ordinal);

            var invoiceDateChanged = rawNextDate != existing.InvoiceDate;

            var normalizedCurrentDntt = string.IsNullOrWhiteSpace(existing.DnttNumber)
                ? null
                : existing.DnttNumber.Trim();
            var normalizedNextDntt = string.IsNullOrWhiteSpace(rawNextDntt)
                ? null
                : rawNextDntt.Trim();
            var dnttChanged = !string.Equals(normalizedNextDntt, normalizedCurrentDntt, StringComparison.Ordinal);

            var metadataChanged = invoiceNumberChanged || invoiceDateChanged || dnttChanged;
            var isInvoicedChanged = targetIsInvoiced != existing.IsInvoiced;

            if (isInvoicedChanged && !canConfirm)
                return Forbid();
            if (metadataChanged && !canEditNumber)
                return Forbid();
            if (existing.IsInvoiced && metadataChanged && !canConfirm)
                return Forbid();
        }

        var normalizedRequest = new UpdateImportInvoiceRequest(rawNextNumber, targetIsInvoiced, rawNextDate, rawNextDntt);
        return await WmsVoucherControllerResponses.ExecuteAsync(
            async () =>
            {
                var updated = await imports.UpdateInvoiceAsync(id, normalizedRequest, ct);
                return updated is null ? null : MaskImportPrices(updated);
            },
            ct);
    }

    [HttpPost("{id}/unapprove")]
    [RequireAnyPermission("wms.imports.unapprove", "wms.imports.approve", "wms.exports.unapprove", "wms.exports.approve")]
    public async Task<ActionResult<ImportDto>> Unapprove(string id, CancellationToken ct)
    {
        var authResult = await EnsureDirectProcurementOrImportPermissionAsync(
            id, "wms.imports.unapprove", "wms.exports.unapprove", ct);
        if (authResult is not null)
            return authResult;

        var existing = await imports.GetByIdAsync(id, ct);
        if (existing is null)
            return NotFound();

        try
        {
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(existing.Project))
                await projectAccess.EnsureCanOperateOnProjectAsync(existing.Project, ct);

            var item = await imports.UnapproveAsync(id, ct);
            return item is null ? NotFound() : Ok(MaskImportPrices(item));
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (StocktakeFreezeConflictException ex)
        {
            return Conflict(ex.Message);
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPut("{id}/receipt-evaluation")]
    [RequireAnyPermission("wms.imports.update", "wms.imports.approve", "wms.exports.update", "wms.exports.approve")]
    public async Task<ActionResult<ImportDto>> UpdateReceiptEvaluation(
        string id,
        [FromBody] UpdateImportReceiptEvaluationRequest request,
        CancellationToken ct)
    {
        var authResult = await EnsureDirectProcurementOrImportPermissionsAsync(
            id, ["wms.imports.update", "wms.imports.approve"], ["wms.exports.update", "wms.exports.approve"], ct);
        if (authResult is not null)
            return authResult;

        try
        {
            var item = await imports.UpdateReceiptEvaluationAsync(id, request.Evaluation, ct);
            return item is null ? NotFound() : Ok(MaskImportPrices(item));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("{id}/attachments")]
    [RequireAnyPermission("wms.imports.update", "wms.imports.approve", "wms.exports.update", "wms.exports.approve")]
    [RequestSizeLimit(10 * 1024 * 1024 + 1024)]
    public async Task<ActionResult<ImportAttachmentDto>> UploadAttachment(
        string id,
        IFormFile file,
        [FromForm] string? kind,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest("Vui lòng chọn file.");
        if (file.Length > 10 * 1024 * 1024)
            return BadRequest("File vượt quá 10MB.");

        var authResult = await EnsureDirectProcurementOrImportPermissionsAsync(
            id, ["wms.imports.update", "wms.imports.approve"], ["wms.exports.update", "wms.exports.approve"], ct);
        if (authResult is not null)
            return authResult;

        try
        {
            await using var stream = file.OpenReadStream();
            var created = await imports.UploadAttachmentAsync(
                id,
                kind ?? "document",
                file.FileName,
                file.ContentType ?? "application/octet-stream",
                stream,
                ct);
            return created is null ? NotFound() : Ok(created);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpDelete("{id}/attachments/{attachmentId:guid}")]
    [RequireAnyPermission("wms.imports.update", "wms.imports.approve", "wms.exports.update", "wms.exports.approve")]
    public async Task<IActionResult> DeleteAttachment(
        string id,
        Guid attachmentId,
        CancellationToken ct)
    {
        var authResult = await EnsureDirectProcurementOrImportPermissionsAsync(
            id, ["wms.imports.update", "wms.imports.approve"], ["wms.exports.update", "wms.exports.approve"], ct);
        if (authResult is not null)
            return authResult;

        try
        {
            var ok = await imports.DeleteAttachmentAsync(id, attachmentId, ct);
            return ok ? NoContent() : NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpGet("{id}/attachments/{attachmentId:guid}/download")]
    [RequirePermission("wms.imports.view:all")]
    public async Task<IActionResult> DownloadAttachment(
        string id,
        Guid attachmentId,
        CancellationToken ct)
    {
        var dto = await imports.GetAttachmentAsync(id, attachmentId, ct);
        if (dto is null) return NotFound();
        try
        {
            var stored = await fileStorage.OpenReadAsync(dto.StorageKey, ct);
            if (stored is null) return NotFound();
            return File(stored.Stream, stored.ResolveContentType(dto.FileName), dto.FileName);
        }
        catch (Exception)
        {
            return NotFound();
        }
    }

    [HttpPost("{id}/submit")]
    [RequirePermission("wms.imports.create")]
    public async Task<ActionResult<ImportDto>> Submit(string id, CancellationToken ct)
    {
        var existing = await imports.GetByIdAsync(id, ct);
        if (existing is null)
            return NotFound();

        if (projectAccess is not null && !string.IsNullOrWhiteSpace(existing.Project))
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(existing.Project, ct);
            }
            catch (ForbiddenException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }
        }

        return await WmsVoucherControllerResponses.ExecuteAsync(
            async () =>
            {
                var submitted = await imports.SubmitAsync(id, ct);
                return submitted is null ? null : MaskImportPrices(submitted);
            },
            ct);
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.imports.update")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();
        ArgumentNullException.ThrowIfNull(db);
        return await WmsVoucherControllerResponses.ClearTransactionsByTypeAsync(
            db, TransactionType.Import, "phiếu nhập kho", ct);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        var isAdmin = AdminRoleCheck.IsAdmin(currentUser, User);
        var canDeleteDraft = isAdmin || (currentUser?.HasPermission("wms.imports.create") ?? false);
        var canCancelPending = isAdmin || (currentUser?.HasPermission("wms.imports.cancel_pending") ?? false);
        if (!canDeleteDraft && !canCancelPending)
            return Forbid();

        var existing = await imports.GetByIdAsync(id, ct);
        if (existing is null)
            return NotFound();

        if (projectAccess is not null && !string.IsNullOrWhiteSpace(existing.Project))
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(existing.Project, ct);
            }
            catch (ForbiddenException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }
        }

        return await WmsVoucherControllerResponses.ExecuteDeleteAsync(
            () => imports.DeleteAsync(id, allowDraft: canDeleteDraft, allowPending: canCancelPending, ct), ct);
    }

    [HttpGet("import-template")]
    [RequirePermission("wms.imports.create")]
    public IActionResult DownloadImportTemplate()
    {
        var bytes = importExcel.GenerateTemplate();
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "phieu-nhap-vat-tu-mau.xlsx");
    }

    [HttpPost("parse-import-file")]
    [RequirePermission("wms.imports.create")]
    [RequestSizeLimit(2 * 1024 * 1024 + 1024)]
    public async Task<ActionResult<ImportParseResultDto>> ParseImportFile(IFormFile file, CancellationToken ct)
    {
        if (file.Length == 0)
            return BadRequest("Vui lòng chọn file import.");
        if (file.Length > 2 * 1024 * 1024)
            return BadRequest("File vượt quá 2MB.");

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".xlsx" or ".xls" or ".csv"))
            return BadRequest("Chỉ chấp nhận file .xlsx, .xls hoặc .csv.");

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await importExcel.ParseImportFileAsync(stream, file.FileName, ct);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
