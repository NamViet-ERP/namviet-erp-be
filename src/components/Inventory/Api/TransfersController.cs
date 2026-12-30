using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/transfers")]
[Authorize]
public class TransfersController(
    ITransferApplicationService transfers,
    IWmsVoucherExcelExportService voucherExport,
    IValidator<CreateTransferDto> createValidator,
    ProjectWarehouseAccessService projectAccess,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null,
    IPurchasingDashboardService? purchasingDashboard = null) : ControllerBase
{
    /// <summary>Thủ kho chỉ thao tác trên dự án được gán: kiểm tra cả kho nguồn lẫn kho đích.</summary>
    private async Task EnsureCanOperateAsync(string? project, string? toProject, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(project))
            await projectAccess.EnsureCanOperateOnProjectAsync(project, ct);
        if (!string.IsNullOrWhiteSpace(toProject))
            await projectAccess.EnsureCanOperateOnProjectAsync(toProject, ct);
    }

    private bool CanViewPrices => User is not null
        ? PriceVisibility.CanViewPrices(User)
        : (currentUser is not null && PriceVisibility.CanViewPrices(currentUser));

    private TransferDto MaskTransferPrices(TransferDto dto)
    {
        if (CanViewPrices)
            return dto;

        return dto with
        {
            TotalAmount = 0m,
            Items = dto.Items
                .Select(i => i with { UnitPrice = 0m, TotalAmount = 0m })
                .ToList(),
        };
    }

    [HttpGet]
    [RequirePermission("wms.transfers.view:all")]
    public async Task<ActionResult<List<TransferDto>>> List(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        CancellationToken ct)
    {
        var rows = await transfers.ListAsync(dateFrom, dateTo, ct);
        var scoped = projectAccess is null ? null : await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
        if (scoped is not null)
        {
            rows = rows.Where(r =>
                (string.IsNullOrWhiteSpace(r.Project) && string.IsNullOrWhiteSpace(r.ToProject))
                || (!string.IsNullOrWhiteSpace(r.Project) && scoped.Contains(r.Project))
                || (!string.IsNullOrWhiteSpace(r.ToProject) && scoped.Contains(r.ToProject))).ToList();
        }
        return Ok(rows.Select(MaskTransferPrices).ToList());
    }

    [HttpGet("export")]
    [RequirePermission("wms.transfers.view:all")]
    public async Task<IActionResult> ExportExcel(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var rows = await transfers.ListAsync(dateFrom, dateTo, ct);
        var scoped = projectAccess is null ? null : await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
        if (scoped is not null)
        {
            rows = rows.Where(r =>
                (string.IsNullOrWhiteSpace(r.Project) && string.IsNullOrWhiteSpace(r.ToProject))
                || (!string.IsNullOrWhiteSpace(r.Project) && scoped.Contains(r.Project))
                || (!string.IsNullOrWhiteSpace(r.ToProject) && scoped.Contains(r.ToProject))).ToList();
        }

        var items = WmsVoucherExportFilters.FilterRows(
            rows,
            status,
            search,
            row => row.Status,
            row => row.VoucherCode,
            row => row.FromWarehouseName,
            row => row.ToWarehouseName,
            row => row.Project,
            row => row.ToProject,
            row => row.ExportPurposeLabel);

        var bytes = voucherExport.BuildTransferWorkbook(items);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"phieu-chuyen-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }

    [HttpGet("/api/warehouse/transfers/project-plan-lines/{projectCode}")]
    [RequireAnyPermission("wms.transfers.create", "wms.transfers.view:all", "purchasing.factory.view", "purchasing.plans.view")]
    public async Task<ActionResult<IReadOnlyList<FactoryProjectPlanLineDto>>> GetProjectPlanLines(
        string projectCode,
        [FromQuery] string warehouseScope = "factory",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode))
            return BadRequest("projectCode là bắt buộc.");
        ArgumentNullException.ThrowIfNull(purchasingDashboard);
        return Ok(await purchasingDashboard.GetFactoryProjectPlanLinesAsync(
            projectCode.Trim(), PriceVisibility.CanViewPrices(User), warehouseScope, ct));
    }

    [HttpGet("{id}")]
    [RequirePermission("wms.transfers.view:all")]
    public async Task<ActionResult<TransferDto>> GetById(string id, CancellationToken ct)
    {
        var item = await transfers.GetByIdAsync(id, ct);
        if (item is null) return NotFound();
        if (projectAccess is not null)
        {
            var scoped = await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
            if (scoped is not null
                && (!string.IsNullOrWhiteSpace(item.Project) || !string.IsNullOrWhiteSpace(item.ToProject)))
            {
                var allowed = (!string.IsNullOrWhiteSpace(item.Project) && scoped.Contains(item.Project))
                    || (!string.IsNullOrWhiteSpace(item.ToProject) && scoped.Contains(item.ToProject));
                if (!allowed)
                {
                    var targetCode = !string.IsNullOrWhiteSpace(item.Project) ? item.Project : item.ToProject;
                    return StatusCode(StatusCodes.Status403Forbidden,
                        $"Bạn không được gán phụ trách kho dự án '{targetCode}'.");
                }
            }
        }
        return Ok(MaskTransferPrices(item));
    }

    [HttpPost]
    [RequirePermission("wms.transfers.create")]
    public async Task<ActionResult<TransferDto>> Create([FromBody] CreateTransferDto dto, CancellationToken ct)
    {
        var validation = await createValidator.ValidateAsync(dto, ct);
        if (!validation.IsValid)
            return BadRequest(string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
        try
        {
            await EnsureCanOperateAsync(dto.Project, dto.ToProject, ct);
            return await WmsVoucherControllerResponses.ExecuteRequiredAsync(
                async () => MaskTransferPrices(await transfers.CreateAsync(dto, ct)), ct);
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
    [RequirePermission("wms.transfers.create")]
    public async Task<ActionResult<TransferDto>> Update(string id, [FromBody] CreateTransferDto dto, CancellationToken ct)
    {
        var validation = await createValidator.ValidateAsync(dto, ct);
        if (!validation.IsValid)
            return BadRequest(string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
        try
        {
            await EnsureCanOperateAsync(dto.Project, dto.ToProject, ct);
            return await WmsVoucherControllerResponses.ExecuteAsync(
                async () =>
                {
                    var updated = await transfers.UpdateAsync(id, dto, ct);
                    return updated is null ? null : MaskTransferPrices(updated);
                }, ct);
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
    [RequirePermission("wms.transfers.approve")]
    public async Task<ActionResult<TransferDto>> Approve(string id, CancellationToken ct)
    {
        var item = await transfers.GetByIdAsync(id, ct);
        if (item is null) return NotFound();
        try
        {
            await EnsureCanOperateAsync(item.Project, item.ToProject, ct);
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        return await WmsVoucherControllerResponses.ExecuteAsync(
            async () =>
            {
                var approved = await transfers.ApproveAsync(id, ct);
                return approved is null ? null : MaskTransferPrices(approved);
            }, ct);
    }

    [HttpPost("{id}/unapprove")]
    [RequirePermission("wms.transfers.approve")]
    public async Task<ActionResult<TransferDto>> Unapprove(string id, CancellationToken ct)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();
        return await WmsVoucherControllerResponses.ExecuteAsync(
            async () =>
            {
                var unapproved = await transfers.UnapproveAsync(id, ct);
                return unapproved is null ? null : MaskTransferPrices(unapproved);
            }, ct);
    }

    [HttpPost("{id}/submit")]
    [RequirePermission("wms.transfers.create")]
    public async Task<ActionResult<TransferDto>> Submit(string id, CancellationToken ct)
    {
        var existing = await transfers.GetByIdAsync(id, ct);
        if (existing is null) return NotFound();
        if (projectAccess is not null)
        {
            try
            {
                await EnsureCanOperateAsync(existing.Project, existing.ToProject, ct);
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
                var submitted = await transfers.SubmitAsync(id, ct);
                return submitted is null ? null : MaskTransferPrices(submitted);
            }, ct);
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.transfers.create")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();
        ArgumentNullException.ThrowIfNull(db);
        return await WmsVoucherControllerResponses.ClearTransactionsByTypeAsync(
            db, TransactionType.Transfer, "phiếu chuyển kho", ct);
    }

    [HttpDelete("{id}")]
    [RequirePermission("wms.transfers.create")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        var item = await transfers.GetByIdAsync(id, ct);
        if (item is null) return NotFound();
        try
        {
            await EnsureCanOperateAsync(item.Project, item.ToProject, ct);
        }
        catch (ForbiddenException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
        }
        return await WmsVoucherControllerResponses.ExecuteDeleteAsync(() => transfers.DeleteAsync(id, ct), ct);
    }
}
