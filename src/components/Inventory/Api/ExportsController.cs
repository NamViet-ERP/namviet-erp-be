using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/exports")]
[Authorize]
public class ExportsController(
    IExportApplicationService exports,
    IWmsVoucherExcelExportService voucherExport,
    IValidator<CreateExportDto> createValidator,
    ProjectWarehouseAccessService projectAccess,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null,
    IExportExcelService? exportExcel = null) : ControllerBase
{
    [HttpGet]
    [RequirePermission("wms.exports.view:all")]
    public async Task<ActionResult<List<ExportDto>>> List(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        CancellationToken ct)
    {
        var rows = await exports.ListAsync(dateFrom, dateTo, ct);
        var scoped = projectAccess is null ? null : await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
        if (scoped is not null)
            rows = rows.Where(r => string.IsNullOrWhiteSpace(r.Project) || scoped.Contains(r.Project)).ToList();
        return Ok(rows);
    }

    [HttpGet("export")]
    [RequirePermission("wms.exports.view:all")]
    public async Task<IActionResult> ExportExcel(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var rows = await exports.ListAsync(dateFrom, dateTo, ct);
        var scoped = projectAccess is null ? null : await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
        if (scoped is not null)
            rows = rows.Where(r => string.IsNullOrWhiteSpace(r.Project) || scoped.Contains(r.Project)).ToList();

        var items = WmsVoucherExportFilters.FilterRows(
            rows,
            status,
            search,
            row => row.Status,
            row => row.VoucherCode,
            row => row.Customer,
            row => row.SoCode,
            row => row.Project);

        var bytes = voucherExport.BuildExportWorkbook(items);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"phieu-xuat-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }

    [HttpGet("{id}")]
    [RequirePermission("wms.exports.view:all")]
    public async Task<ActionResult<ExportDto>> GetById(string id, CancellationToken ct)
    {
        var item = await exports.GetByIdAsync(id, ct);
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
        return Ok(item);
    }

    [HttpGet("{id}/excel")]
    [RequirePermission("wms.exports.view:all")]
    public async Task<IActionResult> ExportSingleExcel(string id, CancellationToken ct)
    {
        var item = await exports.GetByIdAsync(id, ct);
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
        var bytes = voucherExport.BuildSingleExportWorkbook(item);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"phieu-xuat-{item.VoucherCode}.xlsx");
    }

    [HttpPost]
    [RequirePermission("wms.exports.create")]
    public async Task<ActionResult<ExportDto>> Create([FromBody] CreateExportDto dto, CancellationToken ct)
    {
        var validation = await createValidator.ValidateAsync(dto, ct);
        if (!validation.IsValid)
            return BadRequest(string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
        try
        {
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(dto.Project))
                await projectAccess.EnsureCanOperateOnProjectAsync(dto.Project, ct);
            return await WmsVoucherControllerResponses.ExecuteRequiredAsync(() => exports.CreateAsync(dto, ct), ct);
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
    [RequirePermission("wms.exports.update")]
    public async Task<ActionResult<ExportDto>> Update(string id, [FromBody] CreateExportDto dto, CancellationToken ct)
    {
        var validation = await createValidator.ValidateAsync(dto, ct);
        if (!validation.IsValid)
            return BadRequest(string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
        try
        {
            if (projectAccess is not null && !string.IsNullOrWhiteSpace(dto.Project))
                await projectAccess.EnsureCanOperateOnProjectAsync(dto.Project, ct);
            return await WmsVoucherControllerResponses.ExecuteAsync(() => exports.UpdateAsync(id, dto, ct), ct);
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

    [HttpPost("{id}/approve")]
    [RequirePermission("wms.exports.approve")]
    public async Task<ActionResult<ExportDto>> Approve(string id, CancellationToken ct)
    {
        var existing = await exports.GetByIdAsync(id, ct);
        if (existing is null) return NotFound();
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
        return await WmsVoucherControllerResponses.ExecuteAsync(() => exports.ApproveAsync(id, ct), ct);
    }

    [HttpPost("{id}/unapprove")]
    [RequireAnyPermission("wms.exports.unapprove", "wms.exports.approve")]
    public async Task<ActionResult<ExportDto>> Unapprove(string id, CancellationToken ct)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User)
            && !(currentUser?.HasPermission("wms.exports.unapprove") ?? false))
            return Forbid();
        var existing = await exports.GetByIdAsync(id, ct);
        if (existing is null) return NotFound();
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
        return await WmsVoucherControllerResponses.ExecuteAsync(() => exports.UnapproveAsync(id, ct), ct);
    }

    [HttpPost("{id}/submit")]
    [RequirePermission("wms.exports.update")]
    public async Task<ActionResult<ExportDto>> Submit(string id, CancellationToken ct)
    {
        var existing = await exports.GetByIdAsync(id, ct);
        if (existing is null) return NotFound();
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
        return await WmsVoucherControllerResponses.ExecuteAsync(() => exports.SubmitAsync(id, ct), ct);
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.exports.update")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();
        ArgumentNullException.ThrowIfNull(db);
        return await WmsVoucherControllerResponses.ClearTransactionsByTypeAsync(
            db, TransactionType.Export, "phiếu xuất kho", ct);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        var isAdmin = AdminRoleCheck.IsAdmin(currentUser, User);
        var canDeleteDraft = isAdmin || (currentUser?.HasPermission("wms.exports.create") ?? false);
        var canCancelPending = isAdmin || (currentUser?.HasPermission("wms.exports.cancel_pending") ?? false);
        if (!canDeleteDraft && !canCancelPending)
            return Forbid();

        var existing = await exports.GetByIdAsync(id, ct);
        if (existing is not null && projectAccess is not null && !string.IsNullOrWhiteSpace(existing.Project))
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
            () => exports.DeleteAsync(id, allowDraft: canDeleteDraft, allowPending: canCancelPending, ct), ct);
    }

    [HttpGet("import-template")]
    [RequireAnyPermission("wms.exports.create", "wms.exports.update")]
    public IActionResult DownloadImportTemplate()
    {
        ArgumentNullException.ThrowIfNull(exportExcel);
        var bytes = exportExcel.GenerateTemplate();
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "phieu-xuat-vat-tu-mau.xlsx");
    }

    [HttpPost("parse-import-file")]
    [RequireAnyPermission("wms.exports.create", "wms.exports.update")]
    [RequestSizeLimit(10 * 1024 * 1024 + 1024)]
    public async Task<ActionResult<ExportParseResultDto>> ParseImportFile(IFormFile file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(exportExcel);
        if (file.Length == 0)
            return BadRequest("Vui lòng chọn file import.");
        if (file.Length > 10 * 1024 * 1024)
            return BadRequest("File vượt quá 10MB.");

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".xlsx" or ".xls" or ".csv"))
            return BadRequest("Chỉ chấp nhận file .xlsx, .xls hoặc .csv.");

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await exportExcel.ParseImportFileAsync(stream, file.FileName, ct);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
