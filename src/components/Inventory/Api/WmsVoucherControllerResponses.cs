using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Controllers.Wms;

internal static class WmsVoucherControllerResponses
{
    public static async Task<ActionResult<TDto>> ExecuteRequiredAsync<TDto>(
        Func<Task<TDto>> action,
        CancellationToken ct = default)
    {
        try
        {
            var item = await action();
            return new OkObjectResult(item);
        }
        catch (DomainRuleException ex)
        {
            return new BadRequestObjectResult(ex.Message);
        }
        catch (InvalidOperationException)
        {
            return new ObjectResult("Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.")
            {
                StatusCode = StatusCodes.Status500InternalServerError,
            };
        }
    }

    public static async Task<ActionResult<TDto>> ExecuteAsync<TDto>(
        Func<Task<TDto?>> action,
        CancellationToken ct = default)
    {
        try
        {
            var item = await action();
            return item is null ? new NotFoundResult() : new OkObjectResult(item);
        }
        catch (DomainRuleException ex)
        {
            return new BadRequestObjectResult(ex.Message);
        }
        catch (InvalidOperationException)
        {
            return new ObjectResult("Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.")
            {
                StatusCode = StatusCodes.Status500InternalServerError,
            };
        }
    }

    public static async Task<IActionResult> ExecuteDeleteAsync(
        Func<Task<bool>> action,
        CancellationToken ct = default)
    {
        try
        {
            var deleted = await action();
            return deleted ? new NoContentResult() : new NotFoundResult();
        }
        catch (DomainRuleException ex)
        {
            return new BadRequestObjectResult(ex.Message);
        }
        catch (InvalidOperationException)
        {
            return new ObjectResult("Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.")
            {
                StatusCode = StatusCodes.Status500InternalServerError,
            };
        }
    }

    public static async Task<ActionResult<AdminClearResultDto>> ClearTransactionsByTypeAsync(
        WarehouseDbContext db,
        TransactionType type,
        string label,
        CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var all = await db.WarehouseTransactions
            .IgnoreQueryFilters()
            .Where(t => t.DeletedAt == null && t.TransactionType == type)
            .ToListAsync(ct);

        if (all.Count == 0)
            return new OkObjectResult(new AdminClearResultDto(0, 0, 0, $"Danh sách {label} hiện tại đang trống."));

        var deletable = new List<WarehouseTransaction>();
        var skippedCount = 0;

        foreach (var voucher in all)
        {
            var isDeletable = voucher.ApprovalStatus == ApprovalStatus.Draft
                              || voucher.ApprovalStatus == ApprovalStatus.Pending
                              || voucher.ApprovalStatus == ApprovalStatus.Rejected;
            if (isDeletable)
                deletable.Add(voucher);
            else
                skippedCount++;
        }

        if (deletable.Count > 0)
        {
            var ticketCodes = deletable.Select(t => t.TicketCode).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var items = await db.WarehouseTransactionItems
                .Where(i => ticketCodes.Contains(i.TicketCode))
                .ToListAsync(ct);
            if (items.Count > 0)
                db.WarehouseTransactionItems.RemoveRange(items);

            var attachments = await db.WarehouseTransactionAttachments
                .Where(a => ticketCodes.Contains(a.TicketCode))
                .ToListAsync(ct);
            if (attachments.Count > 0)
                db.WarehouseTransactionAttachments.RemoveRange(attachments);

            var reservations = await db.InventoryReservations
                .Where(r => ticketCodes.Contains(r.SourceTicketCode))
                .ToListAsync(ct);
            if (reservations.Count > 0)
                db.InventoryReservations.RemoveRange(reservations);

            db.WarehouseTransactions.RemoveRange(deletable);
            await db.SaveChangesAsync(ct);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);

        var hardDeleted = deletable.Count;
        var total = hardDeleted + skippedCount;
        return new OkObjectResult(new AdminClearResultDto(total, hardDeleted, skippedCount,
            $"Đã xóa {hardDeleted} {label} chưa duyệt (giữ lại {skippedCount} phiếu đã duyệt)."));
    }
}
