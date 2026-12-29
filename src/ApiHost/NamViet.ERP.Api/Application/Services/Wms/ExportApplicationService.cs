using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IExportApplicationService
{
    Task<List<ExportDto>> ListAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default);
    Task<ExportDto?> GetByIdAsync(string id, CancellationToken ct = default);
    Task<ExportDto> CreateAsync(CreateExportDto dto, CancellationToken ct = default);
    Task<ExportDto?> UpdateAsync(string id, CreateExportDto dto, CancellationToken ct = default);
    Task<ExportDto?> ApproveAsync(string id, CancellationToken ct = default);
    Task<ExportDto?> UnapproveAsync(string id, CancellationToken ct = default);
    Task<ExportDto?> SubmitAsync(string id, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, bool allowDraft, bool allowPending, CancellationToken ct = default);
}

public sealed class ExportApplicationService(
    WarehouseDbContext db,
    IInventoryDomainService inventory,
    IStocktakeFreezeGuard stocktakeFreeze,
    ICurrentUser currentUser,
    IWmsCatalogQueryService catalog,
    IImportApplicationService imports,
    IActivityEventWriter? activity = null,
    IMaterialSortOrderService? materialSortOrder = null) : IExportApplicationService
{
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db, currentUser);

    public async Task<List<ExportDto>> ListAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default)
    {
        await inventory.HealPendingDirectExportsAsync(ct);
        var items = await ExportQuery()
            .WhereCreatedBetween(dateFrom, dateTo)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(ct);
        var warehouseNames = await GetWarehouseNamesAsync(items, ct);
        var projectNames = await GetProjectNamesAsync(items, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return items.Select(t =>
        {
            var projectCode = t.ProjectCode ?? t.BeneficiaryProjectCode;
            var projectName = projectCode != null ? projectNames.GetValueOrDefault(projectCode) : null;
            var warehouseName = !string.IsNullOrEmpty(t.WarehouseId)
                ? warehouseNames.GetValueOrDefault(t.WarehouseId)
                : projectName;
            return WmsMapper.ToExport(t, warehouseName, projectName, sortPlan);
        }).ToList();
    }

    public async Task<ExportDto?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        var t = await FindExportAsync(id, ct);
        if (t is null) return null;
        var warehouseName = await ResolveWarehouseNameAsync(t, ct);
        var projectName = await ResolveProjectNameAsync(t, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToExport(t, warehouseName, projectName, sortPlan);
    }

    public async Task<ExportDto> CreateAsync(CreateExportDto dto, CancellationToken ct = default)
    {
        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);

        var approvalStatus = WmsMapper.FromClientApprovalStatus(dto.Status);
        var customCode = string.IsNullOrWhiteSpace(dto.VoucherCode) ? null : dto.VoucherCode.Trim();

        var created = await SequentialCodeHelper.ExecuteWithUniqueRetryAsync(async () =>
        {
            db.ChangeTracker.Clear();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await TicketCodeAllocator.AcquireTypeLockAsync(db, TransactionType.Export, ct);
            await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);

            if (customCode is not null)
            {
                var exists = await db.WarehouseTransactions.IgnoreQueryFilters()
                    .AnyAsync(t => t.TicketCode.ToLower() == customCode.ToLower(), ct);
                if (exists)
                {
                    throw new DomainRuleException(
                        $"Mã phiếu xuất '{customCode}' đã tồn tại. Vui lòng chọn mã khác hoặc để trống để hệ thống tự sinh.");
                }
            }

            var ticketCode = customCode ?? await TicketCodeAllocator.NextAsync(db, TransactionType.Export, ct);

            var transaction = BuildTransaction(dto, ticketCode, approvalStatus);
            var fifoProjectCode = !transaction.IsDirectProcurement && !transaction.IsFactoryDirectIssue
                ? transaction.ProjectCode ?? transaction.BeneficiaryProjectCode
                : null;
            await ValidateAndSnapshotItemsAsync(transaction.Items, fifoProjectCode, ct);

            db.WarehouseTransactions.Add(transaction);

            if (approvalStatus is ApprovalStatus.Draft or ApprovalStatus.Pending)
                await CreateDraftPlannedAsync(transaction, ct);
            else if (approvalStatus == ApprovalStatus.Approved)
                await inventory.ApplyApprovedExportAsync(transaction, ct);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            await db.Entry(transaction).Collection(t => t.Items).LoadAsync(ct);
            foreach (var item in transaction.Items)
                await db.Entry(item).Reference(i => i.Material).LoadAsync(ct);

            var projectName = await ResolveProjectNameAsync(transaction, ct);
            var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
            return WmsMapper.ToExport(transaction, projectName, projectName, sortPlan);
        }, ct: ct);

        if (activity is not null)
        {
            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Wms,
                ActivityActions.ExportCreated,
                $"Tạo phiếu xuất kho [{created.VoucherCode}]",
                ActivityCategories.Export,
                EntityType: "warehouse_export",
                EntityCode: created.VoucherCode), ct);
        }

        return created;
    }

    public async Task<ExportDto?> UpdateAsync(string id, CreateExportDto dto, CancellationToken ct = default)
    {
        var t = await FindExportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể chỉnh sửa.");
        if (t.IsDirectProcurement)
            throw new DomainRuleException(
                "Phiếu xuất thẳng do cung ứng lập từ PO, không sửa trên xuất kho.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (HasPlannedInventory(t.ApprovalStatus))
            await inventory.CancelProjectExportPlannedAsync(t, ct);

        t.WarehouseId = dto.WarehouseId;
        t.SoCode = dto.SoCode;
        t.Customer = dto.Customer;
        t.Notes = dto.Note;
        t.ProjectCode = dto.Project;
        t.BeneficiaryProjectCode = dto.Project;
        var nextStatus = WmsMapper.FromClientApprovalStatus(dto.Status);
        if (nextStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Không thể duyệt phiếu qua cập nhật. Hãy dùng thao tác Duyệt kho.");
        t.ApprovalStatus = nextStatus;
        t.UpdatedAt = DateTime.UtcNow;

        db.WarehouseTransactionItems.RemoveRange(t.Items);
        t.Items = dto.Items.Select(i => new WarehouseTransactionItem
        {
            TicketCode = t.TicketCode,
            MaterialCode = string.IsNullOrEmpty(i.Sku) ? i.ProductId : i.Sku,
            Quantity = i.Qty,
            Notes = string.IsNullOrWhiteSpace(i.Notes) ? null : i.Notes.Trim(),
        }).ToList();
        var fifoProjectCode = !t.IsDirectProcurement && !t.IsFactoryDirectIssue
            ? t.ProjectCode ?? t.BeneficiaryProjectCode
            : null;
        await ValidateAndSnapshotItemsAsync(t.Items, fifoProjectCode, ct);

        if (HasPlannedInventory(t.ApprovalStatus))
            await CreateDraftPlannedAsync(t, ct);

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var projectName = await ResolveProjectNameAsync(t, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToExport(t, projectName, projectName, sortPlan);
    }

    public async Task<ExportDto?> ApproveAsync(string id, CancellationToken ct = default)
    {
        var t = await FindExportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus is ApprovalStatus.Approved or ApprovalStatus.Rejected)
            throw new DomainRuleException($"Phiếu đã ở trạng thái '{t.ApprovalStatus}', không thể duyệt lại.");
        if (t.ApprovalStatus != ApprovalStatus.Pending)
            throw new DomainRuleException("Chỉ phiếu đã chốt dự kiến (Pending) mới được duyệt kho.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode ?? t.BeneficiaryProjectCode], ct);

        if (t.IsDirectProcurement)
        {
            var importCode = t.LinkedTicketCode;
            if (string.IsNullOrWhiteSpace(importCode))
                throw new DomainRuleException("Phiếu xuất thẳng thiếu phiếu nhận hàng liên kết.");
            await imports.ApproveAsync(importCode, request: null, allowExportEvidenceBypass: true, ct);
            t = await FindExportAsync(id, ct);
            if (t is null) return null;
            var directProjectName = await ResolveProjectNameAsync(t, ct);
            var directSortPlan = await SortOrderService.GetSortPlanAsync(ct);
            return WmsMapper.ToExport(t, directProjectName, directProjectName, directSortPlan);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!t.IsDirectProcurement && !t.IsFactoryDirectIssue)
        {
            var fifoProjectCode = t.ProjectCode ?? t.BeneficiaryProjectCode;
            if (!string.IsNullOrWhiteSpace(fifoProjectCode))
            {
                foreach (var item in t.Items)
                {
                    if (item.Quantity <= 0m) continue;
                    var fifoPrice = await inventory.ComputeProjectFifoUnitPriceAsync(
                        fifoProjectCode, item.MaterialCode, item.Quantity, item.KgPerUnit, ct);
                    if (fifoPrice > 0m)
                        item.UnitPrice = fifoPrice;
                    else if (item.UnitPrice <= 0m)
                        item.UnitPrice = await catalog.GetLatestPriceAsync(item.MaterialCode, ct);
                }
            }
        }

        t.ApprovalStatus = ApprovalStatus.Approved;
        t.ApprovedById = currentUser.Id;
        t.ApprovedByName = currentUser.Name;
        t.ApprovedAt = DateTime.UtcNow;
        t.UpdatedAt = DateTime.UtcNow;

        await inventory.ApplyApprovedExportAsync(t, ct);
        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode ?? t.BeneficiaryProjectCode], ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var projectName = await ResolveProjectNameAsync(t, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToExport(t, projectName, projectName, sortPlan);
    }

    public async Task<ExportDto?> UnapproveAsync(string id, CancellationToken ct = default)
    {
        var t = await FindExportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus != ApprovalStatus.Approved)
            throw new DomainRuleException("Chỉ phiếu đã duyệt mới được hủy duyệt.");
        if (t.IsDirectProcurement)
            throw new DomainRuleException("Phiếu xuất thẳng gắn phiếu nhập hàng, vui lòng hủy duyệt trên phiếu nhập liên kết.");

        var hasActiveReturn = await db.WarehouseTransactions.AsNoTracking()
            .AnyAsync(r => r.TransactionType == TransactionType.ExportReturn
                           && r.LinkedTicketCode == t.TicketCode
                           && r.ApprovalStatus != ApprovalStatus.Rejected, ct);
        if (hasActiveReturn)
            throw new DomainRuleException("Không thể hủy duyệt phiếu xuất đã có phiếu hoàn trả chưa từ chối.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode ?? t.BeneficiaryProjectCode], ct);

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await inventory.ReverseApprovedExportAsync(t, ct);

        t.ApprovalStatus = ApprovalStatus.Pending;
        t.WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Pending;
        t.ApprovedById = null;
        t.ApprovedByName = null;
        t.ApprovedAt = null;
        t.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        var projectName = await ResolveProjectNameAsync(t, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToExport(t, projectName, projectName, sortPlan);
    }

    public async Task<ExportDto?> SubmitAsync(string id, CancellationToken ct = default)
    {
        var t = await FindExportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus != ApprovalStatus.Draft)
            throw new DomainRuleException("Chỉ phiếu nháp mới được PM chốt.");
        if (t.IsDirectProcurement)
            throw new DomainRuleException(
                "Phiếu xuất thẳng do cung ứng chốt dự kiến từ PO, không chốt trên xuất kho.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode ?? t.BeneficiaryProjectCode], ct);

        t.ApprovalStatus = ApprovalStatus.Pending;
        t.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var projectName = await ResolveProjectNameAsync(t, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToExport(t, projectName, projectName, sortPlan);
    }

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        DeleteAsync(id, allowDraft: true, allowPending: false, ct);

    public async Task<bool> DeleteAsync(
        string id,
        bool allowDraft,
        bool allowPending,
        CancellationToken ct = default)
    {
        var t = await FindExportAsync(id, ct);
        if (t is null) return false;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể xóa.");
        if (t.IsDirectProcurement)
            throw new DomainRuleException(
                "Phiếu xuất thẳng không xóa trên xuất kho. Hủy phiếu nhận hàng (nháp) trên PO nếu cần.");
        if (t.ApprovalStatus == ApprovalStatus.Draft && !allowDraft)
            throw new DomainRuleException("Bạn không có quyền xóa phiếu xuất kho nháp.");
        if (t.ApprovalStatus == ApprovalStatus.Pending && !allowPending)
            throw new DomainRuleException("Bạn không có quyền hủy phiếu xuất kho dự kiến.");
        if (t.ApprovalStatus != ApprovalStatus.Draft && t.ApprovalStatus != ApprovalStatus.Pending)
            throw new DomainRuleException("Chỉ phiếu nháp hoặc chờ duyệt mới được xóa.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (HasPlannedInventory(t.ApprovalStatus))
            await inventory.CancelProjectExportPlannedAsync(t, ct);
        db.WarehouseTransactions.Remove(t);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (activity is not null && !AdminRoleCheck.IsAdmin(currentUser, null))
        {
            await WmsVoucherAuditHelper.WriteDeletedAsync(
                activity,
                ActivityActions.ExportDeleted,
                ActivityCategories.Export,
                "warehouse_export",
                "phiếu xuất kho",
                t,
                ct);
        }
        return true;
    }

    private static bool HasPlannedInventory(ApprovalStatus status) =>
        status is ApprovalStatus.Draft or ApprovalStatus.Pending;

    private async Task CreateDraftPlannedAsync(WarehouseTransaction transaction, CancellationToken ct)
    {
        if (transaction.IsDirectProcurement)
            return;
        if (string.IsNullOrWhiteSpace(transaction.ProjectCode ?? transaction.BeneficiaryProjectCode))
            return;

        await inventory.CreateProjectExportPlannedAsync(transaction, ct);
    }

    private WarehouseTransaction BuildTransaction(
        CreateExportDto dto, string ticketCode, ApprovalStatus approvalStatus) =>
        new()
        {
            Id = Guid.NewGuid(),
            TicketCode = ticketCode,
            TransactionType = TransactionType.Export,
            WarehouseId = dto.WarehouseId,
            SoCode = dto.SoCode,
            Customer = dto.Customer,
            ProjectCode = dto.Project,
            BeneficiaryProjectCode = dto.Project,
            Notes = dto.Note,
            CreatedById = CreatedByResolver.ResolveId(currentUser) ?? Guid.Empty,
            CreatedByName = CreatedByResolver.Resolve(currentUser, dto.CreatedBy),
            ApprovalStatus = approvalStatus,
            Items = dto.Items.Select(i => new WarehouseTransactionItem
            {
                MaterialCode = string.IsNullOrEmpty(i.Sku) ? i.ProductId : i.Sku,
                Quantity = i.Qty,
                Notes = string.IsNullOrWhiteSpace(i.Notes) ? null : i.Notes.Trim(),
            }).ToList()
        };

    private IQueryable<WarehouseTransaction> ExportQuery() =>
        db.WarehouseTransactions
            .Include(t => t.Items).ThenInclude(i => i.Material)
            .Where(t => t.TransactionType == TransactionType.Export);

    private async Task<WarehouseTransaction?> FindExportAsync(string id, CancellationToken ct)
    {
        if (Guid.TryParse(id, out var guid))
            return await ExportQuery().FirstOrDefaultAsync(t => t.Id == guid, ct);
        return await ExportQuery().FirstOrDefaultAsync(t => t.TicketCode == id, ct);
    }

    private async Task<Dictionary<string, string>> GetWarehouseNamesAsync(
        List<WarehouseTransaction> items, CancellationToken ct)
    {
        var ids = items.Select(i => i.WarehouseId).Where(x => x != null).Distinct().ToList();
        return await db.WmsWarehouses.Where(w => ids.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Name, ct);
    }

    private async Task<Dictionary<string, string>> GetProjectNamesAsync(
        List<WarehouseTransaction> items, CancellationToken ct)
    {
        var codes = items
            .Select(t => t.ProjectCode ?? t.BeneficiaryProjectCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct()
            .ToList();
        return await db.Projects
            .Where(p => codes.Contains(p.ProjectCode))
            .ToDictionaryAsync(p => p.ProjectCode, p => p.ProjectName, ct);
    }

    private async Task<string?> ResolveWarehouseNameAsync(WarehouseTransaction t, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(t.WarehouseId)) return null;
        return await db.WmsWarehouses.Where(w => w.Id == t.WarehouseId)
            .Select(w => w.Name).FirstOrDefaultAsync(ct);
    }

    private async Task<string?> ResolveProjectNameAsync(WarehouseTransaction t, CancellationToken ct)
    {
        var code = t.ProjectCode ?? t.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(code)) return null;
        return await db.Projects.Where(p => p.ProjectCode == code)
            .Select(p => p.ProjectName).FirstOrDefaultAsync(ct);
    }

    private async Task ValidateAndSnapshotItemsAsync(
        IEnumerable<WarehouseTransactionItem> items, string? projectCode, CancellationToken ct)
    {
        var list = items.ToList();
        var materials = await TransactionItemHelper.LoadMaterialsAsync(
            db, list.Select(i => i.MaterialCode), ct);
        TransactionItemHelper.EnsureActiveMaterials(list.Select(i => i.MaterialCode), materials);
        await TransactionItemHelper.ApplySnapshotsAsync(db, list, ct);

        // Giá xuất kho dự án = FIFO theo lịch sử nhập đã duyệt của dự án; fallback về WAC công ty.
        foreach (var item in list)
        {
            if (item.UnitPrice > 0) continue;
            if (!string.IsNullOrWhiteSpace(projectCode))
            {
                var fifoPrice = await inventory.ComputeProjectFifoUnitPriceAsync(
                    projectCode, item.MaterialCode, item.Quantity, item.KgPerUnit, ct);
                if (fifoPrice > 0m)
                {
                    item.UnitPrice = fifoPrice;
                    continue;
                }
            }
            item.UnitPrice = await catalog.GetLatestPriceAsync(item.MaterialCode, ct);
        }
    }
}
