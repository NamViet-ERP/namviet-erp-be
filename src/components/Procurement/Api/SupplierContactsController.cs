using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.SupplierEvaluation;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/warehouse/supplier-contacts")]
[Authorize]
public class SupplierContactsController(
    ISupplierContactService contacts,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null) : ControllerBase
{
    [HttpGet]
    [RequirePermission("wms.suppliers.view:all")]
    public async Task<ActionResult<SupplierContactPagedResponse>> List(
        [FromQuery] int? supplierId = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default) =>
        Ok(await contacts.ListAsync(supplierId, search, page, pageSize, ct));

    [HttpPost]
    [RequirePermission("wms.suppliers.create")]
    public async Task<ActionResult<SupplierContactDto>> Create(
        [FromBody] UpsertSupplierContactRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await contacts.CreateAsync(request, ct));
        }
        catch (PurchasingConflictException ex)
        {
            return ContactFieldError(ex.Message);
        }
    }

    [HttpPut("{id:int}")]
    [RequirePermission("wms.suppliers.update")]
    public async Task<ActionResult<SupplierContactDto>> Update(
        int id, [FromBody] UpsertSupplierContactRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await contacts.UpdateAsync(id, request, ct));
        }
        catch (PurchasingConflictException ex)
        {
            return ContactFieldError(ex.Message);
        }
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.suppliers.delete")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        if (db is null)
            return StatusCode(500, "WarehouseDbContext is not configured.");

        var allContacts = await db.SupplierContacts
            .IgnoreQueryFilters()
            .Where(c => c.DeletedAt == null)
            .ToListAsync(ct);

        if (allContacts.Count == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Danh bạ liên hệ nhà cung cấp hiện tại đang trống."));

        var activeSupplierIds = (await db.Suppliers
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAt == null)
            .Select(s => s.Id)
            .ToListAsync(ct))
            .ToHashSet();

        var toHardDelete = new List<Modules.Warehouse.Domain.Entities.SupplierContact>();
        var softDeletedCount = 0;
        var primarySupplierIds = new HashSet<int>();
        var now = DateTime.UtcNow;

        foreach (var c in allContacts)
        {
            if (c.Role == SupplierContactRoles.Primary && activeSupplierIds.Contains(c.SupplierId))
            {
                c.DeletedAt = now;
                c.UpdatedAt = now;
                primarySupplierIds.Add(c.SupplierId);
                softDeletedCount++;
            }
            else
            {
                toHardDelete.Add(c);
            }
        }

        if (primarySupplierIds.Count > 0)
        {
            var affectedSuppliers = await db.Suppliers
                .Where(s => primarySupplierIds.Contains(s.Id))
                .ToListAsync(ct);
            foreach (var s in affectedSuppliers)
            {
                s.ContactPhone = null;
                s.UpdatedAt = now;
            }
        }

        if (toHardDelete.Count > 0)
            db.SupplierContacts.RemoveRange(toHardDelete);

        await db.SaveChangesAsync(ct);

        var hardDeleted = toHardDelete.Count;
        var total = hardDeleted + softDeletedCount;
        return Ok(new AdminClearResultDto(total, hardDeleted, softDeletedCount,
            $"Đã dọn sạch {total} liên hệ NCC ({hardDeleted} xóa vĩnh viễn, {softDeletedCount} lưu trữ liên hệ chính)."));
    }

    [HttpDelete("{id:int}")]
    [RequirePermission("wms.suppliers.delete")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await contacts.DeleteAsync(id, ct);
        return NoContent();
    }

    private static BadRequestObjectResult ContactFieldError(string message)
    {
        var field = "fullName";
        if (message.Contains("điện thoại", StringComparison.OrdinalIgnoreCase)
            || message.Contains("SĐT", StringComparison.OrdinalIgnoreCase))
            field = "phone";
        else if (message.Contains("Email", StringComparison.OrdinalIgnoreCase))
            field = "email";
        else if (message.Contains("Chức vụ", StringComparison.OrdinalIgnoreCase))
            field = "position";

        return new BadRequestObjectResult(new
        {
            errors = new Dictionary<string, string[]> { [field] = [message] },
        });
    }
}
