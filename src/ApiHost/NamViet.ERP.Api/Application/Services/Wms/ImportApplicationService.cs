using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IImportApplicationService
{
    Task<List<ImportDto>> ListAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default);
    Task<List<ImportDto>> ListApprovedForExportAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default);
    Task<ImportDto?> GetByIdAsync(string id, CancellationToken ct = default);
    Task<ImportDto> CreateAsync(CreateImportDto dto, CancellationToken ct = default);
    Task<ImportDto?> UpdateAsync(string id, CreateImportDto dto, CancellationToken ct = default);
    Task<ImportDto?> ApproveAsync(
        string id,
        ApproveImportRequest? request = null,
        CancellationToken ct = default);
    Task<ImportDto?> ApproveAsync(
        string id,
        ApproveImportRequest? request,
        bool allowExportEvidenceBypass,
        CancellationToken ct = default);
    Task<ImportDto?> UnapproveAsync(string id, CancellationToken ct = default);
    Task<ImportDto?> SubmitAsync(string id, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, bool allowPendingForAdmin, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, bool allowDraft, bool allowPending, CancellationToken ct = default);
    Task<ImportDto> CreateDraftFromPurchaseOrderAsync(
        string poCode,
        CreateImportFromPoRequest? request = null,
        CancellationToken ct = default);
    Task<PoImportPreviewDto> PreviewImportFromPurchaseOrderAsync(
        string poCode,
        string? excludeTicketCode = null,
        CancellationToken ct = default);
    Task<ImportDto?> UpdateReceiptEvaluationAsync(
        string id,
        string? evaluation,
        CancellationToken ct = default);
    Task<ImportDto?> UpdateInvoiceAsync(
        string id,
        UpdateImportInvoiceRequest request,
        CancellationToken ct = default);
    Task<ImportAttachmentDto?> UploadAttachmentAsync(
        string id,
        string kind,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken ct = default);
    Task<ImportAttachmentDto?> GetAttachmentAsync(
        string id,
        Guid attachmentId,
        CancellationToken ct = default);
    Task<bool> DeleteAttachmentAsync(
        string id,
        Guid attachmentId,
        CancellationToken ct = default);
}
public sealed class ImportApplicationService(
    WarehouseDbContext db,
    IInventoryDomainService inventory,
    IProjectBudgetService projectBudget,
    IStocktakeFreezeGuard stocktakeFreeze,
    ICurrentUser currentUser,
    IPurchaseOrderReceiptService poReceipt,
    IPurchaseDefectApplicationService defects,
    ISupplierDeliveryEvaluationService deliveryEvaluations,
    IFileStorage fileStorage,
    IActivityEventWriter activity,
    IMaterialSortOrderService? materialSortOrder = null) : IImportApplicationService
{
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db, currentUser);

    public async Task<List<ImportDto>> ListAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default)
    {
        await inventory.HealPendingDirectExportsAsync(ct);
        var items = await ImportQuery()
            .WhereCreatedBetween(dateFrom, dateTo)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return items.Select(t => WmsMapper.ToImport(t, sortPlan)).ToList();
    }

    public async Task<List<ImportDto>> ListApprovedForExportAsync(
        DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default)
    {
        var items = await ImportQuery()
            .Where(t => t.ApprovalStatus == ApprovalStatus.Approved)
            .WhereApprovedBetween(dateFrom, dateTo)
            .OrderBy(t => t.ApprovedAt)
            .ThenBy(t => t.TicketCode)
            .ToListAsync(ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return items.Select(t => WmsMapper.ToImport(t, sortPlan)).ToList();
    }

    public async Task<ImportDto?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        var suggested = await LoadSuggestedDnttNumbersAsync(t.ReferenceCode, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan) with { SuggestedDnttNumbers = suggested };
    }

    public async Task<ImportDto> CreateAsync(CreateImportDto dto, CancellationToken ct = default)
    {
        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);

        if (dto.Items.Any(i => i.UnitPrice <= 0))
            throw new DomainRuleException("Đơn giá phải lớn hơn 0.");
        if (dto.Items.Any(i => i.VatPercent is < 0m or > 100m))
            throw new DomainRuleException("Thuế suất VAT phải từ 0% đến 100%.");

        var approvalStatus = WmsMapper.FromClientApprovalStatus(dto.Status);

        return await SequentialCodeHelper.ExecuteWithUniqueRetryAsync(async () =>
        {
            db.ChangeTracker.Clear();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await TicketCodeAllocator.AcquireTypeLockAsync(db, TransactionType.Import, ct);
            await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);

            var ticketCode = string.IsNullOrWhiteSpace(dto.VoucherCode)
                ? await TicketCodeAllocator.NextAsync(db, TransactionType.Import, ct)
                : dto.VoucherCode;

            var transaction = BuildTransaction(dto, ticketCode, approvalStatus);
            transaction.WarehouseId = ResolveImportWarehouseId(dto);
            await ValidateAndSnapshotItemsAsync(transaction.Items, ct);
            if (PurchaseOrderReceiptService.SettlesPurchaseOrder(transaction))
                await poReceipt.EnsureImportLinesWithinPoAvailabilityAsync(transaction, ct);

            db.WarehouseTransactions.Add(transaction);

            if (approvalStatus is ApprovalStatus.Draft or ApprovalStatus.Pending)
                await CreateDraftReservationsAsync(transaction, ct);
            if (approvalStatus == ApprovalStatus.Pending)
                await inventory.EnsurePendingDirectExportAsync(transaction, ct);
            else if (approvalStatus == ApprovalStatus.Approved)
            {
                await inventory.ApplyApprovedImportAsync(transaction, ct);
                if (PurchaseOrderReceiptService.SettlesPurchaseOrder(transaction))
                    await poReceipt.ApplyApprovedImportReceiptAsync(transaction, ct);
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            if (IsPurchasingLinked(transaction))
            {
                await WritePurchasingImportActivityAsync(
                    transaction,
                    ActivityActions.ImportCreated,
                    $"Tạo phiếu nhập hàng [{transaction.TicketCode}]",
                    ct);
            }
            else
            {
                await activity.WriteAsync(new ActivityEventWriteRequest(
                    ActivityModules.Wms,
                    ActivityActions.ImportCreated,
                    $"Tạo phiếu nhập kho [{transaction.TicketCode}]",
                    ActivityCategories.Import,
                    EntityType: "warehouse_import",
                    EntityCode: transaction.TicketCode), ct);
            }

            await db.Entry(transaction).Collection(t => t.Items).LoadAsync(ct);
            foreach (var item in transaction.Items)
                await db.Entry(item).Reference(i => i.Material).LoadAsync(ct);
            var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
            return WmsMapper.ToImport(transaction, sortPlan);
        }, ct: ct);
    }

    public async Task<ImportDto?> UpdateAsync(string id, CreateImportDto dto, CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể chỉnh sửa.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (HasPlannedInventory(t.ApprovalStatus))
        {
            await inventory.CancelReservationsAsync(t.TicketCode, ct);
            await inventory.CancelProjectImportPlannedAsync(t, ct);
        }

        t.WarehouseId = ResolveImportWarehouseId(dto);
        t.ReferenceCode = dto.ReferenceCode;
        if (!string.IsNullOrWhiteSpace(dto.PlanCode))
            t.PurchasePlanCode = dto.PlanCode.Trim();
        t.SupplierName = ResolveHeaderSupplier(dto);
        t.WarehouseKeeper = dto.WarehouseKeeper;
        t.WarehouseApprovalStatus = WmsMapper.FromClientKeeperStatus(dto.WarehouseApproval);
        t.IsDirectProcurement = dto.IsDirectProcurement ?? false;
        t.BeneficiaryProjectCode = string.IsNullOrWhiteSpace(dto.Project) ? null : dto.Project.Trim();
        t.Notes = dto.Note;
        var nextStatus = WmsMapper.FromClientApprovalStatus(dto.Status);
        if (nextStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Không thể duyệt phiếu qua cập nhật. Hãy dùng thao tác Duyệt kho.");
        t.ApprovalStatus = nextStatus;
        t.UpdatedAt = DateTime.UtcNow;

        var preservePrices = !PriceVisibility.CanViewPrices(currentUser);
        var previousPricing = preservePrices
            ? t.Items
                .GroupBy(i => $"{i.MaterialCode}|{i.Notes ?? ""}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (g.First().UnitPrice, g.First().VatPercent), StringComparer.OrdinalIgnoreCase)
            : null;

        if (!preservePrices && dto.Items.Any(i => i.UnitPrice <= 0))
            throw new DomainRuleException("Đơn giá phải lớn hơn 0.");
        if (!preservePrices && dto.Items.Any(i => i.VatPercent is < 0m or > 100m))
            throw new DomainRuleException("Thuế suất VAT phải từ 0% đến 100%.");

        db.WarehouseTransactionItems.RemoveRange(t.Items);
        t.Items = dto.Items.Select(i =>
        {
            var materialCode = string.IsNullOrEmpty(i.Sku) ? i.ProductId : i.Sku;
            var key = $"{materialCode}|{i.Notes ?? ""}";
            decimal unitPrice = i.UnitPrice;
            decimal vatPercent = Math.Round(i.VatPercent, 2, MidpointRounding.AwayFromZero);
            if (preservePrices
                && previousPricing is not null
                && previousPricing.TryGetValue(key, out var kept))
            {
                unitPrice = kept.UnitPrice;
                vatPercent = kept.VatPercent;
            }
            if (unitPrice <= 0)
                throw new DomainRuleException(
                    $"Dòng {materialCode}: thiếu đơn giá đã lưu — liên hệ cung ứng cập nhật phiếu.");
            return new WarehouseTransactionItem
            {
                TicketCode = t.TicketCode,
                MaterialCode = materialCode,
                Quantity = i.Qty,
                PlannedQuantity = i.Qty,
                UnitPrice = unitPrice,
                KgPerUnit = i.KgPerUnit is > 0m ? i.KgPerUnit : null,
                VatPercent = vatPercent,
                SupplierId = i.SupplierId,
                SupplierName = ResolveLineSupplierName(i, dto.Supplier),
                Notes = i.Notes,
            };
        }).ToList();
        await ValidateAndSnapshotItemsAsync(t.Items, ct);
        if (PurchaseOrderReceiptService.SettlesPurchaseOrder(t))
            await poReceipt.EnsureImportLinesWithinPoAvailabilityAsync(t, ct);

        if (HasPlannedInventory(t.ApprovalStatus))
            await CreateDraftReservationsAsync(t, ct);
        await inventory.EnsurePendingDirectExportAsync(t, ct);

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([dto.Project], ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan);
    }

    public Task<ImportDto?> ApproveAsync(
        string id,
        ApproveImportRequest? request = null,
        CancellationToken ct = default)
        => ApproveAsync(id, request, allowExportEvidenceBypass: false, ct);

    public async Task<ImportDto?> ApproveAsync(
        string id,
        ApproveImportRequest? request,
        bool allowExportEvidenceBypass,
        CancellationToken ct = default)
    {
        var confirmOverBudget = request?.ConfirmOverBudget ?? false;
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus is ApprovalStatus.Approved or ApprovalStatus.Rejected)
            throw new DomainRuleException(
                t.ApprovalStatus == ApprovalStatus.Approved
                    ? "Phiếu đã duyệt, không thể duyệt lại."
                    : "Phiếu đã từ chối, không thể duyệt lại.");
        if (t.ApprovalStatus != ApprovalStatus.Pending)
            throw new DomainRuleException("Chỉ phiếu đã chốt dự kiến (Pending) mới được duyệt kho.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.BeneficiaryProjectCode], ct);
        // Admin hoặc user có quyền duyệt không cần chứng từ được bỏ qua đánh giá/ảnh/file chứng từ.
        var allowExportBypass = allowExportEvidenceBypass || t.IsDirectProcurement;
        var canBypassEvidence = currentUser.IsInRole(RolePermissionTemplates.AdminRole)
            || currentUser.HasPermission("wms.imports.approve_without_evidence")
            || (allowExportBypass && currentUser.HasPermission("wms.exports.approve_without_evidence"));
        if (!canBypassEvidence)
            EnsureApprovalEvidence(t);

        ApplyReceiveSettlement(t, request);
        if (PurchaseOrderReceiptService.SettlesPurchaseOrder(t))
        {
            if (!string.IsNullOrWhiteSpace(t.ReferenceCode))
            {
                var poCode = t.ReferenceCode.Trim();
                var linkedPo = await db.PurchaseOrders.AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Code == poCode, ct);
                if (linkedPo is not null
                    && string.Equals(linkedPo.ApprovalStatus, PurchaseOrderApprovalStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
                {
                    throw new DomainRuleException($"PO '{t.ReferenceCode}' đã hủy, không thể duyệt nhập thực tế phiếu '{t.TicketCode}'.");
                }
            }

            await poReceipt.EnsureImportLinesWithinPoAvailabilityAsync(t, ct, forApproveSettlement: true);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (HasPlannedInventory(t.ApprovalStatus))
            await inventory.CancelProjectImportPlannedAsync(t, ct);

        foreach (var item in t.Items)
        {
            var planned = item.PlannedQuantity > 0 ? item.PlannedQuantity : item.Quantity;
            item.PlannedQuantity = planned;
            item.Quantity = item.AcceptedQty ?? planned;
        }

        var canViewPrices = PriceVisibility.CanViewPrices(currentUser);
        await projectBudget.EnsureImportApprovalWithinBudgetAsync(
            t,
            confirmOverBudget: confirmOverBudget || !canViewPrices,
            ct);

        t.ApprovalStatus = ApprovalStatus.Approved;
        t.WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Approved;
        t.ApprovedById = currentUser.Id;
        t.ApprovedByName = currentUser.Name;
        t.ApprovedAt = DateTime.UtcNow;
        t.UpdatedAt = DateTime.UtcNow;

        await inventory.ApplyApprovedImportAsync(t, ct);

        var defectTicket = await defects.CreateAndApproveFromImportAsync(t, request?.DefectReason, ct);
        if (!string.IsNullOrWhiteSpace(defectTicket))
            t.LinkedDefectTicketCode = defectTicket;

        if (PurchaseOrderReceiptService.SettlesPurchaseOrder(t))
        {
            await poReceipt.ApplyApprovedImportReceiptAsync(t, ct);
            await deliveryEvaluations.EnsurePendingFromApprovedImportAsync(t, ct);
        }
        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.BeneficiaryProjectCode], ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await WritePurchasingImportActivityAsync(
            t,
            ActivityActions.ImportApproved,
            $"Cập nhật trạng thái duyệt kho phiếu nhập hàng [{t.TicketCode}]",
            ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan);
    }

    public async Task<ImportDto?> UnapproveAsync(string id, CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;

        if (t.ApprovalStatus == ApprovalStatus.Pending)
            return await RevertPendingToDraftAsync(t, ct);

        if (t.ApprovalStatus != ApprovalStatus.Approved)
            throw new DomainRuleException("Chỉ phiếu đã duyệt hoặc chờ duyệt mới được hủy duyệt.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.BeneficiaryProjectCode ?? t.ProjectCode], ct);

        if (!string.IsNullOrWhiteSpace(t.LinkedDefectTicketCode))
        {
            var linkedDefect = await db.PurchaseDefects.AsNoTracking()
                .FirstOrDefaultAsync(d => d.TicketCode == t.LinkedDefectTicketCode, ct);
            if (linkedDefect is not null && !string.Equals(linkedDefect.Status, PurchaseDefectStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
                throw new DomainRuleException(
                    $"Phiếu nhập đã phát sinh phiếu hàng lỗi [{t.LinkedDefectTicketCode}]. Vui lòng hủy duyệt hoặc hủy phiếu hàng lỗi trước.");
            t.LinkedDefectTicketCode = null;
        }

        var wasInvoiced = t.IsInvoiced;
        var prevInvNo = t.InvoiceNumber;
        var prevInvDate = t.InvoiceDate;
        var prevDntt = t.DnttNumber;

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var hasFulfilledReservations = await db.InventoryReservations.AsNoTracking()
            .AnyAsync(r => r.SourceTicketCode == t.TicketCode && r.Status == ReservationStatus.Fulfilled, ct);

        await inventory.ReverseApprovedImportAsync(t, ct);

        foreach (var item in t.Items)
        {
            if (item.PlannedQuantity > 0)
                item.Quantity = item.PlannedQuantity;
            item.AcceptedQty = null;
            item.DefectQty = null;
            item.ShortageQty = null;
            item.DefectLineReason = null;
            item.ShortageLineReason = null;
        }
        t.ShortageReport = null;

        if (!hasFulfilledReservations)
            await CreateDraftReservationsAsync(t, ct);

        t.ApprovalStatus = ApprovalStatus.Pending;
        t.WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Pending;
        t.ApprovedById = null;
        t.ApprovedByName = null;
        t.ApprovedAt = null;
        if (wasInvoiced)
        {
            t.IsInvoiced = false;
            t.InvoicedById = null;
            t.InvoicedByName = null;
            t.InvoicedAt = null;
        }
        t.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        if (PurchaseOrderReceiptService.SettlesPurchaseOrder(t))
        {
            await poReceipt.RevertUnapprovedImportReceiptAsync(t, ct);
            await db.SaveChangesAsync(ct);
        }

        if (tx is not null) await tx.CommitAsync(ct);

        var unapproveMsg = wasInvoiced
            ? $"Hủy duyệt kho phiếu nhập hàng [{t.TicketCode}] (đặt lại trạng thái hóa đơn về Chưa xuất hóa đơn; giữ nháp Số HĐ: {prevInvNo ?? "-"}, Ngày HĐ: {prevInvDate?.ToString("dd/MM/yyyy") ?? "-"}, Số ĐNTT: {prevDntt ?? "-"})"
            : $"Hủy duyệt kho phiếu nhập hàng [{t.TicketCode}]";

        if (IsPurchasingLinked(t))
        {
            await WritePurchasingImportActivityAsync(
                t,
                ActivityActions.ImportUnapproved,
                unapproveMsg,
                ct);
        }
        else if (wasInvoiced)
        {
            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Wms,
                ActivityActions.ImportUnapproved,
                unapproveMsg,
                ActivityCategories.Import,
                EntityType: "warehouse_import",
                EntityCode: t.TicketCode), ct);
        }

        var suggested = await LoadSuggestedDnttNumbersAsync(t.ReferenceCode, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan) with { SuggestedDnttNumbers = suggested };
    }

    /// <summary>
    /// Gán Đạt / Lỗi / Thiếu trên từng dòng. Mặc định (không gửi Lines) = toàn bộ đạt.
    /// </summary>
    private static void ApplyReceiveSettlement(WarehouseTransaction t, ApproveImportRequest? request)
    {
        foreach (var item in t.Items)
        {
            if (item.PlannedQuantity <= 0)
                item.PlannedQuantity = item.Quantity;
        }

        var lines = request?.Lines;
        if (lines is null || lines.Count == 0)
        {
            foreach (var item in t.Items)
            {
                item.AcceptedQty = item.PlannedQuantity;
                item.DefectQty = 0;
                item.ShortageQty = 0;
                item.DefectLineReason = null;
                item.ShortageLineReason = null;
            }
            t.ShortageReport = null;
            return;
        }

        if (lines.Count != t.Items.Count)
            throw new DomainRuleException("Phải gửi đủ mọi dòng kiểm nhận (Đạt / Lỗi / Thiếu).");

        var byId = new Dictionary<int, ApproveImportLineSettlementRequest>();
        foreach (var line in lines)
        {
            if (!byId.TryAdd(line.LineId, line))
                throw new DomainRuleException("Dòng kiểm nhận bị trùng.");
        }

        decimal totalDefect = 0;
        decimal totalShortage = 0;

        foreach (var item in t.Items)
        {
            if (!byId.TryGetValue(item.Id, out var settle))
                throw new DomainRuleException($"Thiếu kiểm nhận cho dòng '{item.MaterialCode}'.");

            var planned = item.PlannedQuantity > 0 ? item.PlannedQuantity : item.Quantity;
            if (settle.AcceptedQty < 0 || settle.DefectQty < 0 || settle.ShortageQty < 0)
                throw new DomainRuleException($"'{item.MaterialCode}': số lượng không được âm.");
            if (Math.Abs(settle.AcceptedQty + settle.DefectQty + settle.ShortageQty - planned) > 0.0001m)
                throw new DomainRuleException(
                    $"'{item.MaterialCode}': Đạt + Lỗi + Thiếu phải bằng SL dự kiến ({planned:0.##}).");

            if (settle.DefectQty > 0 && string.IsNullOrWhiteSpace(settle.DefectLineReason))
                throw new DomainRuleException($"'{item.MaterialCode}': hàng lỗi cần lý do trên dòng.");
            if (settle.ShortageQty > 0 && string.IsNullOrWhiteSpace(settle.ShortageLineReason))
                throw new DomainRuleException($"'{item.MaterialCode}': hàng thiếu cần lý do trên dòng.");

            item.AcceptedQty = settle.AcceptedQty;
            item.DefectQty = settle.DefectQty;
            item.ShortageQty = settle.ShortageQty;
            item.DefectLineReason = string.IsNullOrWhiteSpace(settle.DefectLineReason)
                ? null
                : settle.DefectLineReason.Trim();
            item.ShortageLineReason = string.IsNullOrWhiteSpace(settle.ShortageLineReason)
                ? null
                : settle.ShortageLineReason.Trim();

            totalDefect += settle.DefectQty;
            totalShortage += settle.ShortageQty;
        }

        if (totalShortage > 0)
        {
            if (string.IsNullOrWhiteSpace(request?.ShortageReport))
                throw new DomainRuleException("Có hàng thiếu — bắt buộc nhập báo cáo thiếu hàng.");
            t.ShortageReport = request!.ShortageReport.Trim();
        }
        else
        {
            t.ShortageReport = string.IsNullOrWhiteSpace(request?.ShortageReport)
                ? null
                : request.ShortageReport.Trim();
        }

        if (totalDefect > 0)
        {
            var hasDedicated = t.Attachments.Any(a =>
                string.Equals(a.Kind, "defect_photo", StringComparison.OrdinalIgnoreCase));
            if (!hasDedicated)
                throw new DomainRuleException(
                    "Có hàng lỗi — cần ít nhất 1 ảnh hàng lỗi (mục Ảnh hàng lỗi).");
            if (string.IsNullOrWhiteSpace(t.ReferenceCode))
                throw new DomainRuleException("Hàng lỗi chỉ hỗ trợ phiếu nhập gắn PO.");
        }
    }

    public async Task<ImportDto?> UpdateReceiptEvaluationAsync(
        string id,
        string? evaluation,
        CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể cập nhật đánh giá.");
        t.ReceiptEvaluation = string.IsNullOrWhiteSpace(evaluation) ? null : evaluation.Trim();
        t.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan);
    }

    public async Task<ImportDto?> UpdateInvoiceAsync(
        string id,
        UpdateImportInvoiceRequest request,
        CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus != ApprovalStatus.Approved)
            throw new DomainRuleException("Chỉ phiếu nhập đã duyệt thực tế mới được cập nhật hóa đơn.");

        var normalizedInvoice = string.IsNullOrWhiteSpace(request.InvoiceNumber)
            ? null
            : request.InvoiceNumber.Trim();
        if (normalizedInvoice is { Length: > 100 })
            throw new DomainRuleException("Số hóa đơn không được vượt quá 100 ký tự.");

        var normalizedDntt = string.IsNullOrWhiteSpace(request.DnttNumber)
            ? null
            : request.DnttNumber.Trim();
        if (normalizedDntt is { Length: > 200 })
            throw new DomainRuleException("Số ĐNTT không được vượt quá 200 ký tự.");

        var targetIsInvoiced = request.IsInvoiced ?? t.IsInvoiced;
        if (targetIsInvoiced && string.IsNullOrWhiteSpace(normalizedInvoice))
            throw new DomainRuleException("Vui lòng nhập số hóa đơn trước khi xác nhận đã xuất hóa đơn.");

        t.InvoiceNumber = normalizedInvoice;
        t.InvoiceDate = request.InvoiceDate;
        t.DnttNumber = normalizedDntt;
        t.IsInvoiced = targetIsInvoiced;
        if (targetIsInvoiced)
        {
            t.InvoicedById = currentUser.Id;
            t.InvoicedByName = currentUser.Name;
            t.InvoicedAt = DateTime.UtcNow;
        }
        else
        {
            t.InvoicedById = null;
            t.InvoicedByName = null;
            t.InvoicedAt = null;
        }
        t.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        var suggested = await LoadSuggestedDnttNumbersAsync(t.ReferenceCode, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan) with { SuggestedDnttNumbers = suggested };
    }

    public async Task<ImportAttachmentDto?> UploadAttachmentAsync(
        string id,
        string kind,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể thêm file.");

        var normalizedKind = NormalizeAttachmentKind(kind);
        var safeFileName = Path.GetFileName(fileName).Trim();
        var ext = Path.GetExtension(safeFileName).ToLowerInvariant();
        EnsureAllowedExtension(ext, normalizedKind);

        var relative = $"wms/imports/{t.TicketCode}/{normalizedKind}/{Guid.NewGuid():N}{ext}";
        var stored = await fileStorage.SaveAsync(content, relative, contentType, ct);

        var attachment = new WarehouseTransactionAttachment
        {
            Id = Guid.NewGuid(),
            TicketCode = t.TicketCode,
            Kind = normalizedKind,
            FileName = safeFileName,
            StorageKey = stored.StorageKey,
            UploadedAt = DateTime.UtcNow,
        };
        db.WarehouseTransactionAttachments.Add(attachment);
        t.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new ImportAttachmentDto(
            attachment.Id,
            attachment.Kind,
            attachment.FileName,
            attachment.StorageKey,
            WmsMapper.FormatCreatedAt(attachment.UploadedAt));
    }

    public async Task<ImportAttachmentDto?> GetAttachmentAsync(
        string id,
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        var attachment = t.Attachments.FirstOrDefault(a => a.Id == attachmentId);
        if (attachment is null) return null;
        return new ImportAttachmentDto(
            attachment.Id,
            attachment.Kind,
            attachment.FileName,
            attachment.StorageKey,
            WmsMapper.FormatCreatedAt(attachment.UploadedAt));
    }

    public async Task<bool> DeleteAttachmentAsync(
        string id,
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return false;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể xóa file.");
        var attachment = t.Attachments.FirstOrDefault(a => a.Id == attachmentId);
        if (attachment is null) return false;
        db.WarehouseTransactionAttachments.Remove(attachment);
        t.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<PoImportPreviewDto> PreviewImportFromPurchaseOrderAsync(
        string poCode,
        string? excludeTicketCode = null,
        CancellationToken ct = default) =>
        await poReceipt.PreviewImportFromPoAsync(poCode, excludeTicketCode, ct);

    public async Task<ImportDto> CreateDraftFromPurchaseOrderAsync(
        string poCode,
        CreateImportFromPoRequest? request = null,
        CancellationToken ct = default)
    {
        var issueFromGeneral = request?.IssueFromGeneralWarehouse ?? false;
        if (issueFromGeneral)
            throw new DomainRuleException(
                "Không cho phép cấp từ Kho tồn trên PO xuất thẳng. Vui lòng lập phiếu Chuyển kho (Kho tồn → Kho dự án).");

        var isDirect = request?.IsDirectProcurement ?? false;
        var dto = await poReceipt.BuildImportDraftFromPoAsync(
            poCode,
            request?.Items,
            isDirect,
            ignorePoAvailability: false,
            ct);
        if (string.IsNullOrWhiteSpace(dto.Project) && !string.IsNullOrWhiteSpace(dto.WarehouseId) && isDirect)
            throw new PurchasingConflictException("Đơn mua hàng Kho vật tư phụ chỉ hỗ trợ nhập về Kho vật tư phụ, không hỗ trợ xuất thẳng dự án.");
        return await CreateAsync(dto, ct);
    }

    public async Task<ImportDto?> SubmitAsync(string id, CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return null;
        if (t.ApprovalStatus != ApprovalStatus.Draft)
            throw new DomainRuleException("Chỉ phiếu nháp mới được PM chốt.");

        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.BeneficiaryProjectCode], ct);
        if (PurchaseOrderReceiptService.SettlesPurchaseOrder(t))
            await poReceipt.EnsureImportLinesWithinPoAvailabilityAsync(t, ct);

        t.ApprovalStatus = ApprovalStatus.Pending;
        t.UpdatedAt = DateTime.UtcNow;
        await inventory.EnsurePendingDirectExportAsync(t, ct);
        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.BeneficiaryProjectCode], ct);
        await db.SaveChangesAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Wms,
            ActivityActions.ImportSubmitted,
            $"Chốt dự kiến phiếu nhập [{t.TicketCode}]",
            ActivityCategories.Import,
            EntityType: "warehouse_import",
            EntityCode: t.TicketCode), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan);
    }

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        DeleteAsync(id, allowDraft: true, allowPending: false, ct);

    public Task<bool> DeleteAsync(string id, bool allowPendingForAdmin, CancellationToken ct = default) =>
        DeleteAsync(id, allowDraft: true, allowPending: allowPendingForAdmin, ct);

    public async Task<bool> DeleteAsync(
        string id,
        bool allowDraft,
        bool allowPending,
        CancellationToken ct = default)
    {
        var t = await FindImportAsync(id, ct);
        if (t is null) return false;
        if (t.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException("Phiếu đã duyệt, không thể xóa. Admin vui lòng hủy duyệt trước.");
        if (t.ApprovalStatus == ApprovalStatus.Draft && !allowDraft)
            throw new DomainRuleException("Bạn không có quyền xóa phiếu nhập kho nháp.");
        if (t.ApprovalStatus == ApprovalStatus.Pending && !allowPending)
            throw new DomainRuleException("Chỉ phiếu nháp mới được xóa. Phiếu chờ duyệt không thể xóa.");
        if (t.ApprovalStatus != ApprovalStatus.Draft && t.ApprovalStatus != ApprovalStatus.Pending)
            throw new DomainRuleException("Chỉ phiếu nháp mới được xóa.");

        var linkedExport = await LoadUnapprovedLinkedExportAsync(t, ct);

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (HasPlannedInventory(t.ApprovalStatus))
        {
            await inventory.CancelReservationsAsync(t.TicketCode, ct);
            await inventory.CancelProjectImportPlannedAsync(t, ct);
        }
        if (linkedExport is not null)
            db.WarehouseTransactions.Remove(linkedExport);
        db.WarehouseTransactions.Remove(t);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        if (!AdminRoleCheck.IsAdmin(currentUser, null))
        {
            await WmsVoucherAuditHelper.WriteDeletedAsync(
                activity,
                ActivityActions.ImportDeleted,
                ActivityCategories.Import,
                "warehouse_import",
                "phiếu nhập kho",
                t,
                ct);
        }
        return true;
    }

    private async Task<ImportDto> RevertPendingToDraftAsync(WarehouseTransaction t, CancellationToken ct)
    {
        await stocktakeFreeze.EnsureProjectsNotFrozenAsync([t.BeneficiaryProjectCode ?? t.ProjectCode], ct);
        var linkedExport = await LoadUnapprovedLinkedExportAsync(t, ct);

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (linkedExport is not null)
        {
            db.WarehouseTransactions.Remove(linkedExport);
            t.LinkedTicketCode = null;
        }

        t.ApprovalStatus = ApprovalStatus.Draft;
        t.WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Pending;
        t.ApprovedById = null;
        t.ApprovedByName = null;
        t.ApprovedAt = null;
        t.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await WritePurchasingImportActivityAsync(
            t,
            ActivityActions.ImportCancelledToDraft,
            $"Hủy chờ duyệt phiếu nhập hàng [{t.TicketCode}] về Nháp",
            ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return WmsMapper.ToImport(t, sortPlan);
    }

    private async Task<WarehouseTransaction?> LoadUnapprovedLinkedExportAsync(
        WarehouseTransaction t, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(t.LinkedTicketCode))
            return null;

        var linkedExport = await db.WarehouseTransactions
            .FirstOrDefaultAsync(
                x => x.TransactionType == TransactionType.Export
                     && x.TicketCode == t.LinkedTicketCode,
                ct);
        if (linkedExport is not null && linkedExport.ApprovalStatus == ApprovalStatus.Approved)
            throw new DomainRuleException(
                "Phiếu xuất thẳng liên kết đã được duyệt. Vui lòng hủy duyệt phiếu xuất kho trước.");
        return linkedExport;
    }

    private IQueryable<WarehouseTransaction> ImportQuery() =>
        db.WarehouseTransactions
            .Include(t => t.Items).ThenInclude(i => i.Material)
            .Include(t => t.Attachments)
            .Include(t => t.Supplier)
            .Where(t => t.TransactionType == TransactionType.Import);

    private static void EnsureApprovalEvidence(WarehouseTransaction t)
    {
        var hasEvaluation = !string.IsNullOrWhiteSpace(t.ReceiptEvaluation);
        var hasPhoto = t.Attachments.Any(a => string.Equals(a.Kind, "photo", StringComparison.OrdinalIgnoreCase));
        var hasDocument = t.Attachments.Any(a => string.Equals(a.Kind, "document", StringComparison.OrdinalIgnoreCase));

        if (!hasEvaluation)
            throw new DomainRuleException(
                "Thiếu đánh giá nhận hàng. Nhập đánh giá rồi lưu (hoặc bấm Duyệt kho để tự lưu).");
        if (!hasPhoto)
            throw new DomainRuleException(
                "Thiếu ảnh nhận hàng. Cần ít nhất 1 ảnh nhận hàng.");
        if (!hasDocument)
            throw new DomainRuleException(
                "Thiếu file chứng từ. Cần ít nhất 1 file chứng từ (PDF/Word/Excel).");
    }

    private static string NormalizeAttachmentKind(string? kind)
    {
        var k = kind?.Trim().ToLowerInvariant();
        return k switch
        {
            "photo" => "photo",
            "nameplate" => "nameplate",
            "defect_photo" => "defect_photo",
            _ => "document",
        };
    }

    private static void EnsureAllowedExtension(string ext, string kind)
    {
        if (kind is "photo" or "nameplate" or "defect_photo")
        {
            if (!NamViet.ERP.Api.Services.Storage.FileUploadValidator.IsAllowedExtension(
                    "file" + ext,
                    NamViet.ERP.Api.Services.Storage.FileUploadValidator.WmsImageExtensions))
                throw new DomainRuleException("Ảnh chỉ chấp nhận JPG, PNG, WEBP.");
            return;
        }

        if (!NamViet.ERP.Api.Services.Storage.FileUploadValidator.IsAllowedExtension(
                "file" + ext,
                NamViet.ERP.Api.Services.Storage.FileUploadValidator.WmsDocumentExtensions))
            throw new DomainRuleException("File chứng từ không hợp lệ.");
    }

    private static bool HasPlannedInventory(ApprovalStatus status) =>
        status is ApprovalStatus.Draft or ApprovalStatus.Pending;

    private static string ResolveImportWarehouseId(CreateImportDto dto)
    {
        if (dto.IssueFromGeneralWarehouse)
            throw new DomainRuleException(
                "Không cho phép cấp từ Kho tồn trên phiếu nhập xuất thẳng. Vui lòng lập phiếu Chuyển kho (Kho tồn → Kho dự án).");

        return dto.WarehouseId ?? "";
    }

    private async Task CreateDraftReservationsAsync(WarehouseTransaction transaction, CancellationToken ct)
    {
        if (transaction.IsDirectProcurement || string.IsNullOrWhiteSpace(transaction.BeneficiaryProjectCode))
            return;

        await inventory.CreateProjectImportPlannedAsync(transaction, ct);
    }

    private WarehouseTransaction BuildTransaction(
        CreateImportDto dto, string ticketCode, ApprovalStatus approvalStatus) =>
        new()
        {
            Id = Guid.NewGuid(),
            TicketCode = ticketCode,
            TransactionType = TransactionType.Import,
            WarehouseId = dto.WarehouseId,
            ReferenceCode = dto.ReferenceCode,
            PurchasePlanCode = string.IsNullOrWhiteSpace(dto.PlanCode) ? null : dto.PlanCode.Trim(),
            SupplierId = ResolveHeaderSupplierId(dto),
            SupplierName = ResolveHeaderSupplier(dto),
            WarehouseKeeper = dto.WarehouseKeeper,
            WarehouseApprovalStatus = WmsMapper.FromClientKeeperStatus(dto.WarehouseApproval),
            IsDirectProcurement = dto.IsDirectProcurement ?? false,
            BeneficiaryProjectCode = string.IsNullOrWhiteSpace(dto.Project) ? null : dto.Project.Trim(),
            Notes = dto.Note,
            CreatedById = CreatedByResolver.ResolveId(currentUser) ?? Guid.Empty,
            CreatedByName = CreatedByResolver.Resolve(currentUser, dto.CreatedBy),
            ApprovalStatus = approvalStatus,
            Items = dto.Items.Select(i => new WarehouseTransactionItem
            {
                MaterialCode = string.IsNullOrEmpty(i.Sku) ? i.ProductId : i.Sku,
                Quantity = i.Qty,
                PlannedQuantity = i.Qty,
                UnitPrice = i.UnitPrice,
                KgPerUnit = i.KgPerUnit is > 0m ? i.KgPerUnit : null,
                VatPercent = Math.Round(i.VatPercent, 2, MidpointRounding.AwayFromZero),
                SupplierId = i.SupplierId,
                SupplierName = ResolveLineSupplierName(i, dto.Supplier),
                Notes = i.Notes,
            }).ToList()
        };

    private static string ResolveLineSupplierName(ImportItemDto item, string? headerSupplier)
    {
        if (!string.IsNullOrWhiteSpace(item.Supplier)) return item.Supplier.Trim();
        return headerSupplier?.Trim() ?? "";
    }

    private static int? ResolveHeaderSupplierId(CreateImportDto dto)
    {
        var lineIds = dto.Items
            .Where(i => i.SupplierId is int)
            .Select(i => i.SupplierId!.Value)
            .Distinct()
            .ToList();
        return lineIds.Count == 1 ? lineIds[0] : null;
    }

    private static string ResolveHeaderSupplier(CreateImportDto dto)
    {
        var lineNames = dto.Items
            .Select(i => ResolveLineSupplierName(i, null))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (lineNames.Count == 0)
            return dto.Supplier?.Trim() ?? "";

        if (lineNames.Count == 1)
            return lineNames[0];

        return "Nhiều NCC";
    }

    private async Task ValidateAndSnapshotItemsAsync(
        IEnumerable<WarehouseTransactionItem> items, CancellationToken ct)
    {
        var list = items.ToList();
        var materials = await TransactionItemHelper.LoadMaterialsAsync(
            db, list.Select(i => i.MaterialCode), ct);
        TransactionItemHelper.EnsureActiveMaterials(list.Select(i => i.MaterialCode), materials);
        await TransactionItemHelper.ApplySnapshotsAsync(db, list, ct);
    }

    private static bool IsPurchasingLinked(WarehouseTransaction t) =>
        !string.IsNullOrWhiteSpace(t.PurchasePlanCode)
        || (!string.IsNullOrWhiteSpace(t.ReferenceCode)
            && t.ReferenceCode.StartsWith("PO-", StringComparison.OrdinalIgnoreCase));

    private async Task<List<string>> LoadSuggestedDnttNumbersAsync(string? referenceCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(referenceCode))
            return [];

        var poCode = referenceCode.Trim();
        return await db.PurchasePayments
            .AsNoTracking()
            .Where(p => p.PoCode == poCode && p.Status != PurchasePaymentStatuses.Cancelled)
            .OrderBy(p => p.StageNumber)
            .Select(p => p.Code)
            .ToListAsync(ct);
    }

    private async Task WritePurchasingImportActivityAsync(
        WarehouseTransaction t,
        string action,
        string message,
        CancellationToken ct)
    {
        if (!IsPurchasingLinked(t))
            return;

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            action,
            message,
            ActivityCategories.Import,
            EntityType: "warehouse_import",
            EntityCode: t.TicketCode), ct);
    }

    private async Task<WarehouseTransaction?> FindImportAsync(string id, CancellationToken ct)
    {
        if (Guid.TryParse(id, out var guid))
            return await ImportQuery().FirstOrDefaultAsync(t => t.Id == guid, ct);
        return await ImportQuery().FirstOrDefaultAsync(t => t.TicketCode == id, ct);
    }
}
