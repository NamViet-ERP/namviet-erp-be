using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/warehouses")]
[Authorize]
public class WarehousesController(WarehouseDbContext db, IWmsCatalogQueryService catalog) : ControllerBase
{
    [HttpGet]
    [RequireAnyPermission("wms.warehouse_projects.view", "wms.stock.view:all", "wms.projects.view:all")]
    public async Task<ActionResult<List<WarehouseDto>>> List(CancellationToken ct)
    {
        var warehouses = await db.WmsWarehouses.Where(w => w.DeletedAt == null).ToListAsync(ct);
        var warehouseIds = warehouses.Select(w => w.Id).ToList();
        var totalsByWarehouse = await catalog.GetWarehouseTotalsBatchAsync(warehouseIds, ct);

        var result = warehouses.Select(w =>
        {
            var (stock, value) = totalsByWarehouse.GetValueOrDefault(w.Id);
            return WmsMapper.ToWarehouse(w, stock, value);
        }).ToList();

        return Ok(result);
    }

    [HttpGet("{id}")]
    [RequireAnyPermission("wms.warehouse_projects.view", "wms.stock.view:all", "wms.projects.view:all")]
    public async Task<ActionResult<WarehouseDto>> GetById(string id, CancellationToken ct)
    {
        var w = await db.WmsWarehouses.FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
        if (w is null) return NotFound();
        var (stock, value) = await catalog.GetWarehouseTotalsAsync(w.Id, ct);
        return Ok(WmsMapper.ToWarehouse(w, stock, value));
    }

    [HttpPost]
    [Authorize(Roles = RolePermissionTemplates.AdminRole)]
    public async Task<ActionResult<WarehouseDto>> Create([FromBody] CreateWarehouseDto dto, CancellationToken ct)
    {
        if (!AdminRoleCheck.IsAdmin(null, User))
            return Forbid();

        var id = $"wh-{Guid.NewGuid():N}"[..10];
        var w = new WmsWarehouse
        {
            Id = id,
            Code = dto.Code,
            Name = dto.Name,
            Group = dto.Group,
            Address = dto.Address,
            Branch = dto.Branch,
            Manager = dto.Manager,
            Status = dto.Status
        };
        db.WmsWarehouses.Add(w);
        await db.SaveChangesAsync(ct);
        return Ok(WmsMapper.ToWarehouse(w, 0, 0));
    }

    [HttpPut("{id}")]
    [Authorize(Roles = RolePermissionTemplates.AdminRole)]
    public async Task<ActionResult<WarehouseDto>> Update(string id, [FromBody] UpdateWarehouseDto dto, CancellationToken ct)
    {
        if (!AdminRoleCheck.IsAdmin(null, User))
            return Forbid();

        var w = await db.WmsWarehouses.FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
        if (w is null) return NotFound();

        if (dto.Status is not null)
        {
            var normalizedNext = dto.Status.Trim().ToLowerInvariant();
            var isClosing = normalizedNext is "inactive" or "closed";
            if (isClosing && !string.Equals(w.Status, dto.Status.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                var hasStock = await db.WarehouseInventories.AnyAsync(i => i.WarehouseId == id && i.Qty > 0, ct);
                if (hasStock)
                    return Conflict("Không thể ngừng hoạt động hoặc đóng kho khi vẫn còn tồn kho vật tư.");
            }
            w.Status = dto.Status;
        }

        if (dto.Code is not null) w.Code = dto.Code;
        if (dto.Name is not null) w.Name = dto.Name;
        if (dto.Group is not null) w.Group = dto.Group;
        if (dto.Address is not null) w.Address = dto.Address;
        if (dto.Branch is not null) w.Branch = dto.Branch;
        if (dto.Manager is not null) w.Manager = dto.Manager;
        w.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        var (stock, value) = await catalog.GetWarehouseTotalsAsync(w.Id, ct);
        return Ok(WmsMapper.ToWarehouse(w, stock, value));
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = RolePermissionTemplates.AdminRole)]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        if (!AdminRoleCheck.IsAdmin(null, User))
            return Forbid();

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var w = await db.WmsWarehouses.FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
        if (w is null) return NotFound();

        if (await db.WarehouseInventories.AnyAsync(i => i.WarehouseId == id && i.Qty > 0, ct))
            return Conflict("Không thể xóa kho đang còn tồn kho vật tư.");

        if (await db.WarehouseTransactions.AnyAsync(
                t => t.WarehouseId == id || t.FromWarehouseId == id || t.ToWarehouseId == id, ct))
            return Conflict("Không thể xóa kho đã phát sinh chứng từ nhập/xuất/chuyển kho.");

        if (await db.Stocktakes.AnyAsync(s => s.WarehouseId == id, ct))
            return Conflict("Không thể xóa kho đã phát sinh phiếu kiểm kê.");

        if (await db.ProjectWarehouseKeepers.AnyAsync(
                k => k.ProjectCode == w.Code || k.ProjectCode == w.Id, ct))
            return Conflict("Không thể xóa kho đang có phân công thủ kho.");

        w.DeletedAt = DateTime.UtcNow;
        w.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (tx is not null)
            await tx.CommitAsync(ct);

        return NoContent();
    }
}
