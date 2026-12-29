using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface ITransferApplicationService
{
    Task<List<TransferDto>> ListAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default);
    Task<TransferDto?> GetByIdAsync(string id, CancellationToken ct = default);
    Task<TransferDto> CreateAsync(CreateTransferDto dto, CancellationToken ct = default);
    Task<TransferDto?> UpdateAsync(string id, CreateTransferDto dto, CancellationToken ct = default);
    Task<TransferDto?> ApproveAsync(string id, CancellationToken ct = default);
    Task<TransferDto?> UnapproveAsync(string id, CancellationToken ct = default);
    Task<TransferDto?> SubmitAsync(string id, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);
}

public sealed class TransferApplicationService(
    WarehouseDbContext db,
    IInventoryDomainService inventory,
    IStocktakeFreezeGuard stocktakeFreeze,
    ICurrentUser currentUser,
    IActivityEventWriter? activity = null,
    IMaterialSortOrderService? materialSortOrder = null) : ITransferApplicationService
{
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db, currentUser);

    public async Task<List<TransferDto>> ListAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default)
    {
        var items = await Query()
            .WhereCreatedBetween(dateFrom, dateTo)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(ct);
        var warehouseNames = await GetWarehouseNamesAsync(items, ct);
        var projectNames = await GetProjectNamesAsync(items, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return items.Select(t => MapTransfer(t, warehouseNames, projectNames, sortPlan)).ToList();
    }

    public async Task<TransferDto?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (t is null) return null;
        var warehouseNames = await GetWarehouseNamesAsync([t], ct);
        var projectNames = await GetProjectNamesAsync([t], ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return MapTransfer(t, warehouseNames, projectNames, sortPlan);
    }

    public async Task<TransferDto> CreateAsync(CreateTransferDto dto, CancellationToken ct = default)
    {
        var validationError = await ValidateTransferRequestAsync(dto, ct);
        if (validationError is not null)
            throw new DomainRuleException(validationError);

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project, ResolveBeneficiaryProjectCode(dto)], ct);

        var approvalStatus = WmsMapper.FromClientApprovalStatus(dto.Status);

        var created = await SequentialCodeHelper.ExecuteWithUniqueRetryAsync(async () =>
        {
            db.ChangeTracker.Clear();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await TicketCodeAllocator.AcquireTypeLockAsync(db, TransactionType.Transfer, ct);
            await stocktakeFreeze.EnsureProjectsNotFrozenAsync(
                [dto.Project, ResolveBeneficiaryProjectCode(dto)], ct);

            var ticketCode = string.IsNullOrWhiteSpace(dto.VoucherCode)
                ? await TicketCodeAllocator.NextAsync(db, TransactionType.Transfer, ct)
                : dto.VoucherCode;

            var transaction = await BuildTransactionAsync(dto, ticketCode, approvalStatus, ct);
            await ValidateAndSnapshotItemsAsync(transaction.Items, ct);

            db.WarehouseTransactions.Add(transaction);
            await ApplyDraftOrApprovedAsync(transaction, approvalStatus, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            await db.Entry(transaction).Collection(t => t.Items).LoadAsync(ct);
            foreach (var item in transaction.Items)
                await db.Entry(item).Reference(i => i.Material).LoadAsync(ct);

            return await MapTransferResponseAsync(transaction, ct);
        }, ct: ct);

        if (activity is not null)
        {
            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Wms,
                ActivityActions.TransferCreated,
                $"Tạo phiếu chuyển kho [{created.VoucherCode}]",
                ActivityCategories.Transfer,
                EntityType: "warehouse_transfer",
                EntityCode: created.VoucherCode), ct);
        }

        return created;
    }

    public async Task<TransferDto?> UpdateAsync(string id, CreateTransferDto dto, CancellationToken ct = default)
    {
        var validationError = await ValidateTransferRequestAsync(dto, ct);
        if (validationError is not null)
            throw new DomainRuleException(validationError);

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project, ResolveBeneficiaryProjectCode(dto)], ct);

        var t = await FindAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể chỉnh sửa.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (IsProjectOutbound(t) && HasPlannedInventory(t.ApprovalStatus))
            await inventory.CancelProjectExportPlannedAsync(t, ct);

        var generalWarehouseId = await inventory.GetGeneralWarehouseIdAsync(ct);
        var factoryWarehouseId = await inventory.GetFactoryWarehouseIdAsync(ct);
        var (isFromFactory, isFromGeneral) = ResolveCompanySourceFlags(
            dto, factoryWarehouseId, generalWarehouseId);
        var isCompanyToProject = isFromFactory || isFromGeneral;
        var isCrossProject = !isCompanyToProject && !string.IsNullOrWhiteSpace(dto.ToProject?.Trim());

        t.FromWarehouseId = isFromFactory ? factoryWarehouseId : (isFromGeneral ? generalWarehouseId : dto.FromWarehouseId);
        t.ToWarehouseId = (isCompanyToProject || isCrossProject)
            ? null
            : string.IsNullOrWhiteSpace(dto.ToWarehouseId) ? generalWarehouseId : dto.ToWarehouseId.Trim();
        t.ProjectCode = isCompanyToProject ? null : dto.Project?.Trim();
        t.BeneficiaryProjectCode = ResolveBeneficiaryProjectCode(dto);
        t.IsFactoryDirectIssue = isFromFactory;
        t.ExportPurpose = isFromFactory ? FactoryExportPurposes.Normalize(dto.ExportPurpose) : null;
        t.Notes = dto.Note;
        var nextStatus = WmsMapper.FromClientApprovalStatus(dto.Status);
        if (nextStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Không thể duyệt phiếu qua cập nhật. Hãy dùng thao tác Duyệt kho.");
        t.ApprovalStatus = nextStatus;
        t.UpdatedAt = DateTime.UtcNow;

        db.WarehouseTransactionItems.RemoveRange(t.Items);
        t.Items = MapItems(dto.Items, t.TicketCode);
        await ValidateAndSnapshotItemsAsync(t.Items, ct);

        if (!isCompanyToProject && IsProjectOutbound(t) && HasPlannedInventory(t.ApprovalStatus))
            await inventory.CreateProjectExportPlannedAsync(t, ct);

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync(
            [dto.Project, ResolveBeneficiaryProjectCode(dto)], ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return await MapTransferResponseAsync(t, ct);
    }

    public async Task<TransferDto?> ApproveAsync(string id, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus is ApprovalStatus.Approved or ApprovalStatus.Rejected)
            throw new DomainRuleException($"Phiếu đã ở trạng thái '{t.ApprovalStatus}', không thể duyệt lại.");
        if (t.ApprovalStatus != ApprovalStatus.Pending)
            throw new DomainRuleException("Chỉ phiếu đã chốt dự kiến (Pending) mới được duyệt kho.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode, t.BeneficiaryProjectCode], ct);

        var factoryId = await inventory.GetFactoryWarehouseIdAsync(ct);
        if (IsFactoryToProject(t, factoryId))
        {
            var normalizedPurpose = FactoryExportPurposes.Normalize(t.ExportPurpose);
            if (normalizedPurpose is null)
                throw new DomainRuleException(
                    "Phiếu chuyển từ Kho vật tư phụ bắt buộc có mục đích xuất (CHẾ TẠO hoặc LẮP ĐẶT).");
            t.ExportPurpose = normalizedPurpose;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        t.ApprovalStatus = ApprovalStatus.Approved;
        t.ApprovedById = currentUser.Id;
        t.ApprovedByName = currentUser.Name;
        t.ApprovedAt = DateTime.UtcNow;
        t.UpdatedAt = DateTime.UtcNow;

        await ApplyApprovedTransferAsync(t, ct);
        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode, t.BeneficiaryProjectCode], ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return await MapTransferResponseAsync(t, ct);
    }

    public async Task<TransferDto?> UnapproveAsync(string id, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus != ApprovalStatus.Approved)
            throw new DomainRuleException("Chỉ phiếu đã duyệt mới được hủy duyệt.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode, t.BeneficiaryProjectCode], ct);

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await ReverseApprovedTransferAsync(t, ct);

        t.ApprovalStatus = ApprovalStatus.Pending;
        t.WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Pending;
        t.ApprovedById = null;
        t.ApprovedByName = null;
        t.ApprovedAt = null;
        t.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        return await MapTransferResponseAsync(t, ct);
    }

    public async Task<TransferDto?> SubmitAsync(string id, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus != ApprovalStatus.Draft)
            throw new DomainRuleException("Chỉ phiếu nháp mới được PM chốt.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.ProjectCode, t.BeneficiaryProjectCode], ct);

        t.ApprovalStatus = ApprovalStatus.Pending;
        t.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return await MapTransferResponseAsync(t, ct);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (t is null) return false;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể xóa.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (IsProjectOutbound(t) && HasPlannedInventory(t.ApprovalStatus))
            await inventory.CancelProjectExportPlannedAsync(t, ct);
        db.WarehouseTransactions.Remove(t);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (activity is not null && !AdminRoleCheck.IsAdmin(currentUser, null))
        {
            await WmsVoucherAuditHelper.WriteDeletedAsync(
                activity,
                ActivityActions.TransferDeleted,
                ActivityCategories.Transfer,
                "warehouse_transfer",
                "phiếu chuyển kho",
                t,
                ct);
        }
        return true;
    }

    private static bool HasPlannedInventory(ApprovalStatus status) =>
        status is ApprovalStatus.Draft or ApprovalStatus.Pending;

    private static bool IsProjectOutbound(WarehouseTransaction t) =>
        !string.IsNullOrWhiteSpace(t.ProjectCode);

    private static bool IsCrossProjectTransfer(WarehouseTransaction t) =>
        !string.IsNullOrWhiteSpace(t.ProjectCode)
        && !string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode)
        && !string.Equals(t.ProjectCode, t.BeneficiaryProjectCode, StringComparison.OrdinalIgnoreCase);

    private static bool IsProjectReturn(WarehouseTransaction t) =>
        IsProjectOutbound(t) && !IsCrossProjectTransfer(t);

    private static bool IsFromWarehouse(string? fromWarehouseId, string targetId) =>
        !string.IsNullOrWhiteSpace(fromWarehouseId)
        && string.Equals(fromWarehouseId.Trim(), targetId, StringComparison.OrdinalIgnoreCase);

    private static bool IsFactoryToProject(WarehouseTransaction t, string factoryId) =>
        string.IsNullOrWhiteSpace(t.ProjectCode)
        && IsFromWarehouse(t.FromWarehouseId, factoryId)
        && !string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode);

    private static bool IsGeneralToProject(WarehouseTransaction t, string generalId) =>
        string.IsNullOrWhiteSpace(t.ProjectCode)
        && IsFromWarehouse(t.FromWarehouseId, generalId)
        && !string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode);

    private static bool IsReturnToFactory(WarehouseTransaction t, string factoryId) =>
        IsProjectReturn(t)
        && !string.IsNullOrWhiteSpace(t.ToWarehouseId)
        && string.Equals(t.ToWarehouseId.Trim(), factoryId, StringComparison.OrdinalIgnoreCase);

    private static string? ResolveBeneficiaryProjectCode(CreateTransferDto dto)
    {
        var toProject = dto.ToProject?.Trim();
        return string.IsNullOrWhiteSpace(toProject) ? null : toProject;
    }

    private static (bool IsFromFactory, bool IsFromGeneral) ResolveCompanySourceFlags(
        CreateTransferDto dto, string factoryId, string generalId)
    {
        var hasSourceProject = !string.IsNullOrWhiteSpace(dto.Project);
        var hasTargetProject = !string.IsNullOrWhiteSpace(dto.ToProject);
        var isFromFactory = IsFromWarehouse(dto.FromWarehouseId, factoryId)
            && (!hasSourceProject || hasTargetProject);
        // Legacy project-return payloads sometimes pass FromWarehouseId="wh-general" alongside Project="DA-xxx";
        // a Kho tồn -> Kho dự án transfer never carries a source ProjectCode.
        var isFromGeneral = IsFromWarehouse(dto.FromWarehouseId, generalId) && !hasSourceProject;
        return (isFromFactory, isFromGeneral);
    }

    private async Task<string?> ValidateTransferRequestAsync(CreateTransferDto dto, CancellationToken ct)
    {
        var factoryId = await inventory.GetFactoryWarehouseIdAsync(ct);
        var generalId = await inventory.GetGeneralWarehouseIdAsync(ct);
        var (isFromFactory, isFromGeneral) = ResolveCompanySourceFlags(dto, factoryId, generalId);
        var toProject = dto.ToProject?.Trim();

        if (isFromGeneral && dto.IsFactoryDirectIssue)
            return "Không cho phép xuất thẳng công trường từ Kho tồn. Vui lòng chuyển vào Kho dự án rồi lập phiếu Xuất kho dự án.";
        if (!isFromFactory && !isFromGeneral && dto.IsFactoryDirectIssue)
            return "Xuất thẳng công trường chỉ áp dụng cho phiếu xuất từ Kho vật tư phụ.";

        if (isFromFactory || isFromGeneral)
        {
            var warehouseLabel = isFromFactory ? "Kho vật tư phụ" : "Kho tồn";
            if (!string.IsNullOrWhiteSpace(dto.Project))
                return $"Phiếu chuyển từ {warehouseLabel} không được gắn kho dự án nguồn.";
            if (string.IsNullOrWhiteSpace(toProject))
                return "Vui lòng chọn kho dự án đích.";

            if (isFromFactory && FactoryExportPurposes.Normalize(dto.ExportPurpose) is null)
                return "Vui lòng chọn mục đích xuất hợp lệ cho Kho vật tư phụ (CHẾ TẠO hoặc LẮP ĐẶT).";

            var companyTarget = await db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == toProject, ct);
            if (companyTarget is null)
                return $"Không tìm thấy kho dự án đích '{toProject}'.";
            if (companyTarget.Status != ProjectStatus.Active)
                return $"Kho dự án đích '{toProject}' không ở trạng thái Active.";

            return null;
        }

        if (string.IsNullOrWhiteSpace(dto.Project))
            return "Vui lòng chọn kho dự án nguồn.";

        if (string.IsNullOrWhiteSpace(toProject))
            return null;

        if (string.Equals(dto.Project.Trim(), toProject, StringComparison.OrdinalIgnoreCase))
            return "Kho nguồn và kho đích phải khác nhau.";

        var target = await db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == toProject, ct);
        if (target is null)
            return $"Không tìm thấy kho dự án đích '{toProject}'.";
        if (target.Status != ProjectStatus.Active)
            return $"Kho dự án đích '{toProject}' không ở trạng thái Active.";

        return null;
    }

    private async Task ApplyDraftOrApprovedAsync(
        WarehouseTransaction transaction, ApprovalStatus approvalStatus, CancellationToken ct)
    {
        var factoryId = await inventory.GetFactoryWarehouseIdAsync(ct);
        var generalId = await inventory.GetGeneralWarehouseIdAsync(ct);
        if (IsFactoryToProject(transaction, factoryId) || IsGeneralToProject(transaction, generalId))
        {
            if (approvalStatus == ApprovalStatus.Approved)
                await ApplyApprovedTransferAsync(transaction, ct);
            return;
        }

        if (!IsProjectOutbound(transaction))
        {
            if (approvalStatus == ApprovalStatus.Approved)
                await inventory.ApplyTransferAsync(transaction, ct);
            return;
        }

        if (approvalStatus is ApprovalStatus.Draft or ApprovalStatus.Pending)
            await inventory.CreateProjectExportPlannedAsync(transaction, ct);
        else if (approvalStatus == ApprovalStatus.Approved)
            await ApplyApprovedTransferAsync(transaction, ct);
    }

    private async Task ApplyApprovedTransferAsync(WarehouseTransaction transaction, CancellationToken ct)
    {
        var factoryId = await inventory.GetFactoryWarehouseIdAsync(ct);
        var generalId = await inventory.GetGeneralWarehouseIdAsync(ct);
        if (IsFactoryToProject(transaction, factoryId))
            await inventory.ApplyFactoryToProjectAsync(transaction, ct);
        else if (IsGeneralToProject(transaction, generalId))
            await inventory.ApplyGeneralToProjectAsync(transaction, ct);
        else if (IsCrossProjectTransfer(transaction))
            await inventory.ApplyCrossProjectTransferAsync(transaction, ct);
        else if (IsReturnToFactory(transaction, factoryId))
            await inventory.ApplyReturnToFactoryAsync(transaction, ct);
        else if (IsProjectReturn(transaction))
            await inventory.ApplyReturnToGeneralAsync(transaction, ct);
        else
            await inventory.ApplyTransferAsync(transaction, ct);
    }

    private async Task ReverseApprovedTransferAsync(WarehouseTransaction transaction, CancellationToken ct)
    {
        var factoryId = await inventory.GetFactoryWarehouseIdAsync(ct);
        var generalId = await inventory.GetGeneralWarehouseIdAsync(ct);
        if (IsFactoryToProject(transaction, factoryId))
            await inventory.ReverseFactoryToProjectAsync(transaction, ct);
        else if (IsGeneralToProject(transaction, generalId))
            await inventory.ReverseGeneralToProjectAsync(transaction, ct);
        else if (IsCrossProjectTransfer(transaction))
            await inventory.ReverseCrossProjectTransferAsync(transaction, ct);
        else if (IsReturnToFactory(transaction, factoryId))
            await inventory.ReverseReturnToFactoryAsync(transaction, ct);
        else if (IsProjectReturn(transaction))
            await inventory.ReverseReturnToGeneralAsync(transaction, ct);
        else
            await inventory.ReverseTransferAsync(transaction, ct);
    }

    private async Task<WarehouseTransaction> BuildTransactionAsync(
        CreateTransferDto dto, string ticketCode, ApprovalStatus approvalStatus, CancellationToken ct)
    {
        var generalWarehouseId = await inventory.GetGeneralWarehouseIdAsync(ct);
        var factoryWarehouseId = await inventory.GetFactoryWarehouseIdAsync(ct);
        var (isFromFactory, isFromGeneral) = ResolveCompanySourceFlags(dto, factoryWarehouseId, generalWarehouseId);
        var isCompanyToProject = isFromFactory || isFromGeneral;
        var isCrossProject = !isCompanyToProject && !string.IsNullOrWhiteSpace(dto.ToProject?.Trim());

        return new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = ticketCode,
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = isFromFactory ? factoryWarehouseId : (isFromGeneral ? generalWarehouseId : dto.FromWarehouseId),
            ToWarehouseId = (isCompanyToProject || isCrossProject)
                ? null
                : string.IsNullOrWhiteSpace(dto.ToWarehouseId) ? generalWarehouseId : dto.ToWarehouseId.Trim(),
            ProjectCode = isCompanyToProject ? null : dto.Project?.Trim(),
            BeneficiaryProjectCode = ResolveBeneficiaryProjectCode(dto),
            IsFactoryDirectIssue = isFromFactory,
            ExportPurpose = isFromFactory ? FactoryExportPurposes.Normalize(dto.ExportPurpose) : null,
            Notes = dto.Note,
            CreatedById = CreatedByResolver.ResolveId(currentUser) ?? Guid.Empty,
            CreatedByName = CreatedByResolver.Resolve(currentUser, dto.CreatedBy),
            ApprovalStatus = approvalStatus,
            Items = MapItems(dto.Items, ticketCode),
        };
    }

    private static List<WarehouseTransactionItem> MapItems(
        IEnumerable<TransferItemDto> items, string ticketCode) =>
        items.Select(i => new WarehouseTransactionItem
        {
            TicketCode = ticketCode,
            MaterialCode = string.IsNullOrEmpty(i.Sku) ? i.ProductId : i.Sku,
            Quantity = i.Qty,
            ConstructionPhase = string.IsNullOrWhiteSpace(i.ConstructionPhase) ? null : i.ConstructionPhase.Trim(),
            PurchasePlanLineId = i.PurchasePlanLineId,
        }).ToList();

    private async Task<TransferDto> MapTransferResponseAsync(WarehouseTransaction t, CancellationToken ct)
    {
        var factoryId = await inventory.GetFactoryWarehouseIdAsync(ct);
        var generalId = await inventory.GetGeneralWarehouseIdAsync(ct);
        var projectName = await ResolveProjectNameAsync(t.ProjectCode, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);

        if (IsFactoryToProject(t, factoryId))
        {
            var fromFactoryName = await ResolveWarehouseNameAsync(factoryId, ct) ?? "Kho vật tư phụ";
            var toProjectName = await ResolveProjectNameAsync(t.BeneficiaryProjectCode, ct);
            var toLabel = t.IsFactoryDirectIssue
                ? $"{toProjectName ?? t.BeneficiaryProjectCode} (Xuất thẳng)"
                : (toProjectName ?? t.BeneficiaryProjectCode);
            return WmsMapper.ToTransfer(t, fromName: fromFactoryName, toName: toLabel, toProjectName: toProjectName, sortPlan: sortPlan);
        }

        if (IsGeneralToProject(t, generalId))
        {
            var fromGeneralName = await ResolveWarehouseNameAsync(generalId, ct) ?? "Kho tồn";
            var toProjectName = await ResolveProjectNameAsync(t.BeneficiaryProjectCode, ct);
            return WmsMapper.ToTransfer(t, fromName: fromGeneralName, toName: toProjectName ?? t.BeneficiaryProjectCode, toProjectName: toProjectName, sortPlan: sortPlan);
        }

        if (IsCrossProjectTransfer(t))
        {
            var toProjectName = await ResolveProjectNameAsync(t.BeneficiaryProjectCode, ct);
            return WmsMapper.ToTransfer(t, projectName: projectName, toName: toProjectName, toProjectName: toProjectName, sortPlan: sortPlan);
        }

        if (IsReturnToFactory(t, factoryId))
        {
            var factoryName = await ResolveWarehouseNameAsync(factoryId, ct) ?? "Kho vật tư phụ";
            return WmsMapper.ToTransfer(t, toName: factoryName, projectName: projectName, sortPlan: sortPlan);
        }

        var generalName = await ResolveGeneralWarehouseNameAsync(ct) ?? "Kho tồn";
        return WmsMapper.ToTransfer(t, toName: generalName, projectName: projectName, sortPlan: sortPlan);
    }

    private static TransferDto MapTransfer(
        WarehouseTransaction t,
        Dictionary<string, string> warehouseNames,
        Dictionary<string, string> projectNames,
        MaterialSortOrderPlan? sortPlan = null)
    {
        var projectName = t.ProjectCode != null ? projectNames.GetValueOrDefault(t.ProjectCode) : null;
        if (string.IsNullOrWhiteSpace(t.ProjectCode)
            && !string.IsNullOrWhiteSpace(t.FromWarehouseId)
            && !string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode))
        {
            var fromName = warehouseNames.GetValueOrDefault(t.FromWarehouseId) ?? t.FromWarehouseId;
            var toProjectName = projectNames.GetValueOrDefault(t.BeneficiaryProjectCode);
            var toLabel = t.IsFactoryDirectIssue
                ? $"{toProjectName ?? t.BeneficiaryProjectCode} (Xuất thẳng)"
                : (toProjectName ?? t.BeneficiaryProjectCode);
            return WmsMapper.ToTransfer(t, fromName: fromName, toName: toLabel, toProjectName: toProjectName, sortPlan: sortPlan);
        }

        if (IsCrossProjectTransfer(t))
        {
            var toProjectName = t.BeneficiaryProjectCode != null
                ? projectNames.GetValueOrDefault(t.BeneficiaryProjectCode)
                : null;
            return WmsMapper.ToTransfer(t, projectName: projectName, toName: toProjectName, toProjectName: toProjectName, sortPlan: sortPlan);
        }

        var toName = !string.IsNullOrEmpty(t.ToWarehouseId)
            ? warehouseNames.GetValueOrDefault(t.ToWarehouseId)
            : null;
        return WmsMapper.ToTransfer(t, toName: toName, projectName: projectName, sortPlan: sortPlan);
    }

    private IQueryable<WarehouseTransaction> Query() =>
        db.WarehouseTransactions
            .Include(t => t.Items).ThenInclude(i => i.Material)
            .Where(t => t.TransactionType == TransactionType.Transfer);

    private async Task<WarehouseTransaction?> FindAsync(string id, CancellationToken ct)
    {
        if (Guid.TryParse(id, out var guid))
            return await Query().FirstOrDefaultAsync(t => t.Id == guid, ct);
        return await Query().FirstOrDefaultAsync(t => t.TicketCode == id, ct);
    }

    private async Task<Dictionary<string, string>> GetWarehouseNamesAsync(
        List<WarehouseTransaction> items, CancellationToken ct)
    {
        var ids = items
            .SelectMany(i => new[] { i.FromWarehouseId, i.ToWarehouseId })
            .Where(x => x != null).Distinct().ToList();
        return await db.WmsWarehouses.Where(w => ids.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Name, ct);
    }

    private async Task<Dictionary<string, string>> GetProjectNamesAsync(
        List<WarehouseTransaction> items, CancellationToken ct)
    {
        var codes = items
            .SelectMany(t => new[] { t.ProjectCode, t.BeneficiaryProjectCode })
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct()
            .ToList();
        return await db.Projects
            .Where(p => codes.Contains(p.ProjectCode))
            .ToDictionaryAsync(p => p.ProjectCode, p => p.ProjectName, ct);
    }

    private async Task<string?> ResolveProjectNameAsync(string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        return await db.Projects.Where(p => p.ProjectCode == code)
            .Select(p => p.ProjectName).FirstOrDefaultAsync(ct);
    }

    private async Task<string?> ResolveGeneralWarehouseNameAsync(CancellationToken ct)
    {
        var generalId = await inventory.GetGeneralWarehouseIdAsync(ct);
        return await ResolveWarehouseNameAsync(generalId, ct);
    }

    private async Task<string?> ResolveWarehouseNameAsync(string warehouseId, CancellationToken ct) =>
        await db.WmsWarehouses.Where(w => w.Id == warehouseId)
            .Select(w => w.Name).FirstOrDefaultAsync(ct);

    private async Task ValidateAndSnapshotItemsAsync(
        IEnumerable<WarehouseTransactionItem> items, CancellationToken ct)
    {
        var list = items.ToList();
        var materials = await TransactionItemHelper.LoadMaterialsAsync(
            db, list.Select(i => i.MaterialCode), ct);
        TransactionItemHelper.EnsureActiveMaterials(list.Select(i => i.MaterialCode), materials);
        await TransactionItemHelper.ApplySnapshotsAsync(db, list, ct);
    }
}
