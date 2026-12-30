using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/warehouse/supplier-groups")]
[Authorize]
public class SupplierGroupsController(
    ISupplierGroupService groups,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null) : ControllerBase
{
    [HttpGet]
    [RequirePermission("wms.suppliers.view:all")]
    public async Task<ActionResult<SupplierGroupPagedResponse>> List(
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default) =>
        Ok(await groups.ListAsync(search, page, pageSize, ct));

    [HttpGet("{id:int}")]
    [RequirePermission("wms.suppliers.view:all")]
    public async Task<ActionResult<SupplierGroupDto>> GetById(int id, CancellationToken ct) =>
        Ok(await groups.GetAsync(id, ct));

    [HttpPost]
    [RequirePermission("wms.suppliers.create")]
    public async Task<ActionResult<SupplierGroupDto>> Create(
        [FromBody] UpsertSupplierGroupRequest request, CancellationToken ct)
    {
        var created = await groups.CreateAsync(request, ct);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [HttpPut("{id:int}")]
    [RequirePermission("wms.suppliers.update")]
    public async Task<ActionResult<SupplierGroupDto>> Update(
        int id, [FromBody] UpsertSupplierGroupRequest request, CancellationToken ct) =>
        Ok(await groups.UpdateAsync(id, request, ct));

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.suppliers.delete")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        if (db is null)
            return StatusCode(500, "WarehouseDbContext is not configured.");

        var allGroups = await db.SupplierGroups
            .IgnoreQueryFilters()
            .Where(g => g.DeletedAt == null)
            .ToListAsync(ct);

        if (allGroups.Count == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Danh mục nhóm nhà cung cấp hiện tại đang trống."));

        var usedGroupIds = (await db.SupplierGroupMembers
            .Select(m => m.SupplierGroupId)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet();

        // Protect ancestors of used groups
        var byId = allGroups.ToDictionary(g => g.Id);
        var protectedIds = new HashSet<int>(usedGroupIds);
        foreach (var gid in usedGroupIds)
        {
            var cur = gid;
            while (byId.TryGetValue(cur, out var node) && node.ParentGroupId is int pid && protectedIds.Add(pid))
            {
                cur = pid;
            }
        }

        var unused = allGroups.Where(g => !protectedIds.Contains(g.Id)).ToList();
        var keptCount = allGroups.Count - unused.Count;
        var now = DateTime.UtcNow;

        foreach (var g in allGroups.Where(g => usedGroupIds.Contains(g.Id)))
        {
            g.DeletedAt = now;
            g.UpdatedAt = now;
        }

        // Delete bottom-up: children (ParentGroupId != null) before parents (ParentGroupId == null)
        if (unused.Count > 0)
        {
            var unusedChildren = unused.Where(g => g.ParentGroupId != null).ToList();
            var unusedParents = unused.Where(g => g.ParentGroupId == null).ToList();

            if (unusedChildren.Count > 0)
            {
                db.SupplierGroups.RemoveRange(unusedChildren);
                await db.SaveChangesAsync(ct);
            }
            if (unusedParents.Count > 0)
            {
                db.SupplierGroups.RemoveRange(unusedParents);
                await db.SaveChangesAsync(ct);
            }
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }

        var hardDeleted = unused.Count;
        var total = hardDeleted + keptCount;
        return Ok(new AdminClearResultDto(total, hardDeleted, keptCount,
            $"Đã dọn sạch {total} nhóm nhà cung cấp ({hardDeleted} xóa vĩnh viễn, {keptCount} lưu trữ/giữ lại do có NCC liên kết)."));
    }

    [HttpDelete("{id:int}")]
    [RequirePermission("wms.suppliers.delete")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await groups.DeleteAsync(id, ct);
        return NoContent();
    }

    [HttpGet("{id:int}/members")]
    [RequirePermission("wms.suppliers.view:all")]
    public async Task<ActionResult<IReadOnlyList<SupplierGroupMemberDto>>> Members(
        int id, CancellationToken ct) =>
        Ok(await groups.ListMembersAsync(id, ct));

    [HttpPut("{id:int}/members")]
    [RequirePermission("wms.suppliers.update")]
    public async Task<ActionResult<IReadOnlyList<SupplierGroupMemberDto>>> SetMembers(
        int id, [FromBody] SetSupplierGroupMembersRequest request, CancellationToken ct) =>
        Ok(await groups.SetMembersAsync(id, request, ct));
}
