using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/stocktakes")]
[Authorize]
public class StocktakesController(
    WarehouseDbContext db,
    ICurrentUser currentUser,
    ProjectWarehouseAccessService projectAccess,
    IStocktakeApplicationService stocktakes,
    IInventoryDomainService? inventory = null,
    IActivityEventWriter? activity = null,
    IMaterialSortOrderService? materialSortOrder = null) : ControllerBase
{
    private IInventoryDomainService Inventory => inventory ?? new InventoryDomainService(db);
    private IMaterialSortOrderService SortOrderService => materialSortOrder ?? new MaterialSortOrderService(db, currentUser);
    /// <summary>Duyệt / hủy / đóng-mở băng là hành động vòng đời - cần quyền duyệt (Admin bypass như PermissionAuthorizationHandler).</summary>
    private bool CanApproveStocktakes =>
        currentUser.IsInRole(RolePermissionTemplates.AdminRole)
        || currentUser.HasPermission("wms.stocktakes.approve");

    [HttpGet]
    [RequirePermission("wms.stocktakes.view:all")]
    public async Task<ActionResult<List<StocktakeDto>>> List(CancellationToken ct)
    {
        var items = await db.Stocktakes
            .Include(s => s.Items)
            .Where(s => s.DeletedAt == null)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
        var scoped = projectAccess is null ? null : await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
        if (scoped is not null)
        {
            var companyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var whId in items.Select(s => s.WarehouseId).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (await Inventory.IsCompanyWarehouseIdAsync(whId, ct))
                    companyIds.Add(whId);
            }
            items = items
                .Where(s => companyIds.Contains(s.WarehouseId) || scoped.Contains(s.WarehouseId))
                .ToList();
        }
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return Ok(items.Select(s => WmsMapper.ToStocktake(s, sortPlan)).ToList());
    }

    [HttpGet("{id}")]
    [RequirePermission("wms.stocktakes.view:all")]
    public async Task<ActionResult<StocktakeDto>> GetById(string id, CancellationToken ct)
    {
        var s = await FindAsync(id, ct);
        if (s is null) return NotFound();
        if (projectAccess is not null && !await Inventory.IsCompanyWarehouseIdAsync(s.WarehouseId, ct))
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(s.WarehouseId, ct);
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
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return Ok(WmsMapper.ToStocktake(s, sortPlan));
    }

    [HttpPost]
    [RequirePermission("wms.stocktakes.create")]
    public async Task<ActionResult<StocktakeDto>> Create([FromBody] CreateStocktakeDto dto, CancellationToken ct)
    {
        var projectCode = dto.WarehouseId?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(projectCode))
            return BadRequest("Vui lòng chọn kho dự án kiểm kê.");

        var requestedStatus = string.IsNullOrWhiteSpace(dto.Status) ? "pending" : dto.Status;
        if (requestedStatus != "pending")
            return BadRequest("Phiếu kiểm kê mới phải ở trạng thái chờ duyệt. Vui lòng dùng chức năng duyệt phiếu.");

        var isCompanyWarehouse = await Inventory.IsCompanyWarehouseIdAsync(projectCode, ct);
        string warehouseId;
        string defaultWarehouseName;
        if (isCompanyWarehouse)
        {
            (warehouseId, defaultWarehouseName) = await EnsureCompanyWarehouseAsync(projectCode, ct);
        }
        else
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(projectCode, ct);
            }
            catch (ForbiddenException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ex.Message);
            }

            var project = await db.Projects
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.ProjectCode == projectCode && p.DeletedAt == null, ct);
            if (project is null)
                return BadRequest($"Không tìm thấy kho dự án '{projectCode}'.");

            warehouseId = await EnsureProjectWarehouseAsync(projectCode, project.ProjectName, ct);
            defaultWarehouseName = project.ProjectName;
        }

        if (dto.Items == null || dto.Items.Count == 0)
            return BadRequest("Phiếu kiểm kê phải có ít nhất 1 vật tư.");

        var items = dto.Items.Select(i =>
        {
            var matCode = string.IsNullOrWhiteSpace(i.Sku) ? (i.ProductId ?? "").Trim() : i.Sku.Trim();
            var sku = string.IsNullOrWhiteSpace(i.Sku) ? matCode : i.Sku.Trim();
            var name = string.IsNullOrWhiteSpace(i.Name) ? matCode : i.Name.Trim();
            var reason = string.IsNullOrWhiteSpace(i.Reason) ? null : i.Reason.Trim();
            if (reason != null && reason.Length > 500) reason = reason[..500];

            return new StocktakeItem
            {
                MaterialCode = matCode,
                Sku = sku,
                Name = name,
                ActualQty = i.ActualQty,
                Reason = reason,
            };
        }).ToList();

        if (items.Any(i => string.IsNullOrWhiteSpace(i.MaterialCode)))
            return BadRequest("Mã vật tư trong phiếu kiểm kê không được để trống.");
        if (items.Any(i => i.ActualQty < 0))
            return BadRequest("Số lượng kiểm kê thực tế không được âm.");
        if (items.Select(i => i.MaterialCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            return BadRequest("Mỗi vật tư chỉ được xuất hiện một lần trong phiếu kiểm kê.");

        await EnsureMaterialsExistAsync(items, ct);
        await CaptureInventorySnapshotAsync(warehouseId, items, ct);

        var s = await SequentialCodeHelper.ExecuteWithUniqueRetryAsync(async () =>
        {
            string voucherCode;
            if (!string.IsNullOrWhiteSpace(dto.VoucherCode))
            {
                voucherCode = dto.VoucherCode.Trim();
            }
            else
            {
                var existingCodes = await db.Stocktakes
                    .IgnoreQueryFilters()
                    .Select(st => st.VoucherCode)
                    .ToListAsync(ct);
                var nextSeq = SequentialCodeHelper.NextSequence(existingCodes, "KK-");
                voucherCode = Stocktake.GenerateVoucherCode(nextSeq);
            }

            var stocktake = new Stocktake
            {
                Id = $"st-{Guid.NewGuid():N}"[..10],
                VoucherCode = voucherCode,
                VoucherDate = WmsMapper.ParseClientDate(dto.Date),
                CreatedById = CreatedByResolver.ResolveId(currentUser) ?? Guid.Empty,
                CreatedByName = CreatedByResolver.Resolve(currentUser, dto.CreatedBy),
                Status = requestedStatus,
                WarehouseId = warehouseId,
                WarehouseName = string.IsNullOrWhiteSpace(dto.WarehouseName) ? defaultWarehouseName : dto.WarehouseName,
                Condition = string.IsNullOrWhiteSpace(dto.Condition) ? "counting" : dto.Condition,
                IsFrozen = dto.IsFrozen,
                Note = dto.Note ?? "",
                Items = items.Select(i => new StocktakeItem
                {
                    MaterialCode = i.MaterialCode,
                    Sku = i.Sku,
                    Name = i.Name,
                    SystemQty = i.SystemQty,
                    ActualQty = i.ActualQty,
                    Diff = i.Diff,
                    Reason = i.Reason,
                }).ToList(),
            };
            foreach (var item in stocktake.Items) item.StocktakeId = stocktake.Id;

            db.Stocktakes.Add(stocktake);
            await db.SaveChangesAsync(ct);
            return stocktake;
        }, maxAttempts: 5, ct: ct);

        if (activity is not null)
        {
            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Wms,
                ActivityActions.StocktakeCreated,
                $"Tạo phiếu kiểm kê [{s.VoucherCode}]",
                ActivityCategories.Stocktake,
                EntityType: "warehouse_stocktake",
                EntityCode: s.VoucherCode), ct);
        }

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return Ok(WmsMapper.ToStocktake(s, sortPlan));
    }

    [HttpPut("{id}")]
    [RequirePermission("wms.stocktakes.create")]
    public async Task<ActionResult<StocktakeDto>> Update(string id, [FromBody] StocktakeDto dto, CancellationToken ct)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"wms_stocktake_{id}", ct);
        var s = await FindAsync(id, ct);
        if (s is null) return NotFound();
        if (s.Status == "approved")
            throw new DomainRuleException("Phiếu kiểm kê đã duyệt, không thể chỉnh sửa.");
        if (s.Status == "cancelled")
            throw new DomainRuleException("Phiếu kiểm kê đã hủy, không thể chỉnh sửa.");

        // Chặn bypass flow duyệt: update chỉ cho phép sửa nội dung; duyệt phải qua endpoint /approve,
        // hủy và đóng/mở băng yêu cầu quyền duyệt kiểm kê.
        if (!string.IsNullOrEmpty(dto.Status) && dto.Status != s.Status)
        {
            if (dto.Status == "approved")
                return BadRequest("Không thể chuyển phiếu kiểm kê sang trạng thái đã duyệt qua cập nhật. Vui lòng dùng chức năng duyệt phiếu.");
            if (dto.Status == "cancelled")
            {
                if (!CanApproveStocktakes)
                    return StatusCode(StatusCodes.Status403Forbidden, "Bạn không có quyền hủy phiếu kiểm kê.");
            }
            else if (dto.Status != "pending")
            {
                return BadRequest($"Trạng thái phiếu kiểm kê '{dto.Status}' không hợp lệ.");
            }
        }

        if (dto.IsFrozen != s.IsFrozen && !CanApproveStocktakes)
            return StatusCode(StatusCodes.Status403Forbidden, "Bạn không có quyền thay đổi trạng thái đóng băng của phiếu kiểm kê.");

        if (!string.IsNullOrWhiteSpace(dto.WarehouseId) && dto.WarehouseId != s.WarehouseId)
            return BadRequest("Không thể đổi kho của phiếu đã kiểm đếm. Vui lòng hủy phiếu này và tạo phiếu kiểm kê mới cho kho cần kiểm đếm.");

        var isCompanyWarehouse = await Inventory.IsCompanyWarehouseIdAsync(s.WarehouseId, ct);
        if (!isCompanyWarehouse)
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(s.WarehouseId, ct);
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

        if (!string.IsNullOrWhiteSpace(dto.WarehouseId))
        {
            if (isCompanyWarehouse)
            {
                var (whId, defaultName) = await EnsureCompanyWarehouseAsync(dto.WarehouseId, ct);
                s.WarehouseId = whId;
                s.WarehouseName = string.IsNullOrWhiteSpace(dto.WarehouseName) ? defaultName : dto.WarehouseName;
            }
            else
            {
                var project = await db.Projects
                    .AsNoTracking()
                    .FirstOrDefaultAsync(p => p.ProjectCode == dto.WarehouseId && p.DeletedAt == null, ct);
                if (project is null)
                    return BadRequest($"Không tìm thấy kho dự án '{dto.WarehouseId}'.");
                var whId = await EnsureProjectWarehouseAsync(dto.WarehouseId, project.ProjectName, ct);
                s.WarehouseId = whId;
                s.WarehouseName = string.IsNullOrWhiteSpace(dto.WarehouseName) ? project.ProjectName : dto.WarehouseName;
            }
        }

        if (!string.IsNullOrEmpty(dto.VoucherCode))
            s.VoucherCode = dto.VoucherCode;
        if (!string.IsNullOrEmpty(dto.Date))
            s.VoucherDate = WmsMapper.ParseClientDate(dto.Date);
        if (!string.IsNullOrEmpty(dto.Status))
            s.Status = dto.Status;
        if (!string.IsNullOrEmpty(dto.Condition))
            s.Condition = dto.Condition;
        s.IsFrozen = dto.IsFrozen;
        s.Note = dto.Note ?? s.Note;
        s.UpdatedAt = DateTime.UtcNow;

        if (dto.Items.Count > 0)
        {
            var items = dto.Items.Select(i =>
            {
                var matCode = string.IsNullOrWhiteSpace(i.Sku) ? (i.ProductId ?? "").Trim() : i.Sku.Trim();
                var sku = string.IsNullOrWhiteSpace(i.Sku) ? matCode : i.Sku.Trim();
                var name = string.IsNullOrWhiteSpace(i.Name) ? matCode : i.Name.Trim();
                var reason = string.IsNullOrWhiteSpace(i.Reason) ? null : i.Reason.Trim();
                if (reason != null && reason.Length > 500) reason = reason[..500];

                return new StocktakeItem
                {
                    StocktakeId = s.Id,
                    MaterialCode = matCode,
                    Sku = sku,
                    Name = name,
                    ActualQty = i.ActualQty,
                    Reason = reason,
                };
            }).ToList();

            if (items.Any(i => string.IsNullOrWhiteSpace(i.MaterialCode)))
                return BadRequest("Mã vật tư trong phiếu kiểm kê không được để trống.");
            if (items.Any(i => i.ActualQty < 0))
                return BadRequest("Số lượng kiểm kê thực tế không được âm.");
            if (items.Select(i => i.MaterialCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
                return BadRequest("Mỗi vật tư chỉ được xuất hiện một lần trong phiếu kiểm kê.");

            await EnsureMaterialsExistAsync(items, ct);
            // A quantity correction, metadata edit, or freeze toggle is not a recount.
            // Existing lines keep the inventory baseline recorded with their count.
            var countedItems = s.Items.ToDictionary(i => i.MaterialCode, StringComparer.OrdinalIgnoreCase);
            var newItems = new List<StocktakeItem>();
            foreach (var item in items)
            {
                if (countedItems.TryGetValue(item.MaterialCode, out var countedItem))
                {
                    item.SystemQty = countedItem.SystemQty;
                    item.Diff = item.ActualQty - item.SystemQty;
                }
                else
                {
                    newItems.Add(item);
                }
            }
            if (newItems.Count > 0)
                await CaptureInventorySnapshotAsync(s.WarehouseId, newItems, ct);

            db.StocktakeItems.RemoveRange(s.Items);
            s.Items = items;
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return Ok(WmsMapper.ToStocktake(s, sortPlan));
    }

    [HttpPost("{id}/approve")]
    [RequirePermission("wms.stocktakes.approve")]
    public async Task<ActionResult<StocktakeDto>> Approve(string id, CancellationToken ct)
    {
        var s = await db.Stocktakes.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAt == null, ct);
        if (s is null) return NotFound();
        if (!await Inventory.IsCompanyWarehouseIdAsync(s.WarehouseId, ct))
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(s.WarehouseId, ct);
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
        return await WmsVoucherControllerResponses.ExecuteAsync(() => stocktakes.ApproveAsync(id, ct), ct);
    }

    [HttpPost("{id}/unapprove")]
    [RequirePermission("wms.stocktakes.approve")]
    public async Task<ActionResult<StocktakeDto>> Unapprove(string id, CancellationToken ct)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();
        return await WmsVoucherControllerResponses.ExecuteAsync(() => stocktakes.UnapproveAsync(id, ct), ct);
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.stocktakes.create")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var all = await db.Stocktakes
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAt == null)
            .ToListAsync(ct);

        if (all.Count == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Danh sách phiếu kiểm kê hiện tại đang trống."));

        var deletable = new List<Stocktake>();
        var skippedCount = 0;

        foreach (var s in all)
        {
            var isProtected = string.Equals(s.Status, "completed", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(s.Status, "approved", StringComparison.OrdinalIgnoreCase);
            if (isProtected)
                skippedCount++;
            else
                deletable.Add(s);
        }

        if (deletable.Count > 0)
        {
            var ids = deletable.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var items = await db.StocktakeItems
                .Where(i => ids.Contains(i.StocktakeId))
                .ToListAsync(ct);
            if (items.Count > 0)
                db.StocktakeItems.RemoveRange(items);

            db.Stocktakes.RemoveRange(deletable);
            await db.SaveChangesAsync(ct);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);

        var hardDeleted = deletable.Count;
        var total = hardDeleted + skippedCount;
        return Ok(new AdminClearResultDto(total, hardDeleted, skippedCount,
            $"Đã xóa {hardDeleted} phiếu kiểm kê chưa hoàn thành (giữ lại {skippedCount} phiếu đã duyệt/hoàn thành)."));
    }

    [HttpDelete("{id}")]
    [RequirePermission("wms.stocktakes.create")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"wms_stocktake_{id}", ct);
        var s = await FindAsync(id, ct);
        if (s is null) return NotFound();
        if (s.Status == "approved")
            throw new DomainRuleException("Phiếu kiểm kê đã duyệt, không thể xóa.");
        if (!await Inventory.IsCompanyWarehouseIdAsync(s.WarehouseId, ct))
        {
            try
            {
                await projectAccess.EnsureCanOperateOnProjectAsync(s.WarehouseId, ct);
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
        s.DeletedAt = DateTime.UtcNow;
        s.IsFrozen = false;
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return NoContent();
    }

    private async Task CaptureInventorySnapshotAsync(string warehouseOrProjectId, List<StocktakeItem> items, CancellationToken ct)
    {
        var codes = items.Select(i => i.MaterialCode).ToList();
        Dictionary<string, decimal> quantities;
        if (await Inventory.IsCompanyWarehouseIdAsync(warehouseOrProjectId, ct))
        {
            quantities = await db.WarehouseInventories.AsNoTracking()
                .Where(i => i.WarehouseId == warehouseOrProjectId && codes.Contains(i.MaterialCode))
                .ToDictionaryAsync(i => i.MaterialCode, i => i.Qty, ct);
        }
        else
        {
            quantities = await db.ProjectInventories.AsNoTracking()
                .Where(i => i.ProjectCode == warehouseOrProjectId && codes.Contains(i.MaterialCode))
                .ToDictionaryAsync(i => i.MaterialCode, i => i.ActualImportQty - i.ActualExportQty, ct);
        }
        foreach (var item in items)
        {
            item.SystemQty = quantities.GetValueOrDefault(item.MaterialCode);
            item.Diff = item.ActualQty - item.SystemQty;
        }
    }

    private async Task<(string Id, string Name)> EnsureCompanyWarehouseAsync(string warehouseId, CancellationToken ct)
    {
        var generalId = await Inventory.GetGeneralWarehouseIdAsync(ct);
        var isGeneral = string.Equals(warehouseId.Trim(), generalId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(warehouseId.Trim(), WmsWarehouseIds.General, StringComparison.OrdinalIgnoreCase);

        if (isGeneral)
        {
            await Inventory.EnsureGeneralWarehouseAsync(generalId, ct);
            var wh = await db.WmsWarehouses.AsNoTracking().FirstOrDefaultAsync(w => w.Id == generalId, ct);
            return (generalId, wh?.Name ?? "Kho tồn");
        }

        var factoryId = await Inventory.GetFactoryWarehouseIdAsync(ct);
        await Inventory.EnsureFactoryWarehouseAsync(factoryId, ct);
        var factoryWh = await db.WmsWarehouses.AsNoTracking().FirstOrDefaultAsync(w => w.Id == factoryId, ct);
        return (factoryId, factoryWh?.Name ?? "Kho vật tư phụ");
    }

    private async Task<Stocktake?> FindAsync(string id, CancellationToken ct) =>
        await db.Stocktakes.Include(s => s.Items)
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAt == null, ct);


    private async Task EnsureMaterialsExistAsync(List<StocktakeItem> items, CancellationToken ct)
    {
        var itemMaterialCodes = items.Select(i => i.MaterialCode).Distinct().ToList();
        var existingMaterialCodes = await db.Materials.IgnoreQueryFilters()
            .Where(m => itemMaterialCodes.Contains(m.MaterialCode))
            .Select(m => m.MaterialCode)
            .ToListAsync(ct);
        var missingCodes = itemMaterialCodes.Except(existingMaterialCodes, StringComparer.OrdinalIgnoreCase).ToList();
        if (missingCodes.Count > 0)
        {
            foreach (var code in missingCodes)
            {
                var refItem = items.FirstOrDefault(i => string.Equals(i.MaterialCode, code, StringComparison.OrdinalIgnoreCase));
                db.Materials.Add(new Material
                {
                    MaterialCode = code,
                    MaterialName = refItem?.Name ?? code,
                    Unit = "cái",
                    IsActive = true,
                });
            }
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Stocktake.WarehouseId stores project code (app convention) but EF FK targets warehouses.Id.
    /// Ensure a mirror row exists so SaveChanges succeeds for projects without demo warehouse seed.
    /// </summary>
    private async Task<string> EnsureProjectWarehouseAsync(string projectCode, string projectName, CancellationToken ct)
    {
        var existing = await db.WmsWarehouses
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(w => w.Id == projectCode || w.Code == projectCode, ct);

        if (existing != null)
        {
            if (existing.DeletedAt != null)
            {
                existing.DeletedAt = null;
                existing.Status = "active";
                if (!string.IsNullOrWhiteSpace(projectName))
                    existing.Name = projectName;
                await db.SaveChangesAsync(ct);
            }
            return existing.Id;
        }

        db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = projectCode,
            Code = projectCode,
            Name = string.IsNullOrWhiteSpace(projectName) ? projectCode : projectName,
            Group = "Kho dự án",
            Address = "",
            Branch = "",
            Manager = "",
            Status = "active",
        });
        await db.SaveChangesAsync(ct);
        return projectCode;
    }
}
