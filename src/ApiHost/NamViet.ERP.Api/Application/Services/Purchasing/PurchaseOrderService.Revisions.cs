using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public sealed partial class PurchaseOrderService
{
    private static readonly JsonSerializerOptions RevisionJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<PurchaseOrderRevisionDto>?> ListRevisionsAsync(
        string code, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        var exists = await db.PurchaseOrders.AsNoTracking().AnyAsync(o => o.Code == trimmed, ct);
        if (!exists) return null;

        var rows = await db.PurchaseOrderRevisions.AsNoTracking()
            .Where(r => r.PoCode == trimmed)
            .OrderByDescending(r => r.RevisionNumber)
            .ToListAsync(ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return rows.Select(r => ToRevisionDto(r, sortPlan)).ToList();
    }

    public async Task<PurchaseOrderRevisionDto?> CreateRevisionAsync(
        string code, CreatePurchaseOrderRevisionRequest? request, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(trimmed, ct)) return null;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Code == trimmed, ct);
        if (order is null) return null;

        EnsureOrderAllowsRevision(order);

        var existingRevisions = await db.PurchaseOrderRevisions
            .Where(r => r.PoCode == order.Code)
            .ToListAsync(ct);

        var hasActive = existingRevisions.Any(r =>
            r.Status is PurchaseOrderRevisionStatuses.Draft
                or PurchaseOrderRevisionStatuses.PendingL1
                or PurchaseOrderRevisionStatuses.PendingL2);
        if (hasActive)
            throw new PurchasingConflictException(
                "PO đang có một phiên bản sửa đổi chưa hoàn tất (nháp hoặc chờ duyệt). Vui lòng xử lý hoặc xóa trước khi tạo mới.");

        var now = DateTime.UtcNow;
        var actorId = CreatedByResolver.ResolveId(currentUser);
        var actorName = CreatedByResolver.Resolve(currentUser);
        var baselineLines = BuildBaselineLines(order.Items);
        var baselineJson = JsonSerializer.Serialize(baselineLines, RevisionJsonOptions);

        var maxRev = 0;
        if (existingRevisions.Count == 0)
        {
            var v1 = new PurchaseOrderRevision
            {
                PoCode = order.Code,
                RevisionNumber = 1,
                Status = PurchaseOrderRevisionStatuses.Approved,
                Reason = "Phiên bản gốc (baseline)",
                OrderDate = order.OrderDate,
                Note = order.Note,
                TotalAmount = order.TotalAmount,
                PreviousTotalAmount = order.TotalAmount,
                LinesJson = baselineJson,
                CreatedById = order.CreatedById ?? actorId,
                CreatedByName = order.CreatedByName ?? actorName,
                CreatedAt = order.ApprovedAt ?? order.CreatedAt,
                L1ApprovedById = order.L1ApprovedById,
                L1ApprovedByName = order.L1ApprovedByName,
                L1ApprovedAt = order.L1ApprovedAt,
                L2ApprovedById = order.L2ApprovedById ?? order.ApprovedById,
                L2ApprovedByName = order.L2ApprovedByName ?? order.ApprovedByName,
                L2ApprovedAt = order.L2ApprovedAt ?? order.ApprovedAt,
                UpdatedAt = now,
            };
            db.PurchaseOrderRevisions.Add(v1);
            maxRev = 1;
        }
        else
        {
            maxRev = existingRevisions.Max(r => r.RevisionNumber);
        }

        var nextRevNumber = maxRev + 1;
        var draft = new PurchaseOrderRevision
        {
            PoCode = order.Code,
            RevisionNumber = nextRevNumber,
            Status = PurchaseOrderRevisionStatuses.Draft,
            Reason = string.IsNullOrWhiteSpace(request?.Reason) ? null : request.Reason.Trim(),
            OrderDate = order.OrderDate,
            Note = order.Note,
            TotalAmount = order.TotalAmount,
            PreviousTotalAmount = order.TotalAmount,
            LinesJson = baselineJson,
            CreatedById = actorId,
            CreatedByName = actorName,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.PurchaseOrderRevisions.Add(draft);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoUpdated,
            $"Tạo bản sửa đổi v{nextRevNumber} cho đơn đặt hàng [{order.Code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: order.Code), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToRevisionDto(draft, sortPlan);
    }

    public async Task<PurchaseOrderRevisionDto?> UpdateRevisionAsync(
        string code, int revisionId, UpdatePurchaseOrderRevisionRequest request, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(trimmed, ct)) return null;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .Include(o => o.Plan)
                .ThenInclude(p => p!.Lines)
            .FirstOrDefaultAsync(o => o.Code == trimmed, ct);
        if (order is null) return null;

        var revision = await db.PurchaseOrderRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PoCode == order.Code, ct);
        if (revision is null) return null;

        var isEditable = revision.Status is PurchaseOrderRevisionStatuses.Draft
            or PurchaseOrderRevisionStatuses.Rejected;
        if (!isEditable)
            throw new PurchasingConflictException("Chỉ sửa được bản sửa đổi ở trạng thái nháp hoặc bị từ chối.");

        if (request.Lines is null || request.Lines.Count == 0)
            throw new PurchasingConflictException("Bản sửa đổi PO phải có ít nhất một dòng.");

        var plan = order.Plan ?? await RequirePlanAsync(order.PlanCode, ct);
        var builtLines = await ValidateAndBuildRevisionLinesAsync(order, plan, request.Lines, ct);

        var newTotal = Math.Round(
            builtLines
                .Where(l => !string.Equals(l.ChangeType, PurchaseOrderRevisionChangeTypes.Removed, StringComparison.OrdinalIgnoreCase))
                .Sum(l => l.LineAmount),
            2);

        revision.Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        revision.OrderDate = request.OrderDate ?? revision.OrderDate ?? order.OrderDate;
        revision.Note = request.Note is null ? null : (string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim());
        revision.PreviousTotalAmount = order.TotalAmount;
        revision.TotalAmount = newTotal;
        revision.LinesJson = JsonSerializer.Serialize(builtLines, RevisionJsonOptions);

        if (string.Equals(revision.Status, PurchaseOrderRevisionStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
        {
            revision.Status = PurchaseOrderRevisionStatuses.Draft;
            revision.RejectedById = null;
            revision.RejectedByName = null;
            revision.RejectedAt = null;
            revision.RejectReason = null;
        }

        revision.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToRevisionDto(revision, sortPlan);
    }

    public async Task<PurchaseOrderRevisionDto?> SubmitRevisionAsync(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(trimmed, ct)) return null;

        var revision = await db.PurchaseOrderRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PoCode == trimmed, ct);
        if (revision is null) return null;

        var canSubmit = revision.Status is PurchaseOrderRevisionStatuses.Draft
            or PurchaseOrderRevisionStatuses.Rejected;
        if (!canSubmit)
            throw new PurchasingConflictException("Chỉ gửi duyệt được bản sửa đổi ở trạng thái nháp hoặc bị từ chối.");

        if (string.IsNullOrWhiteSpace(revision.Reason))
            throw new PurchasingConflictException("Vui lòng nhập lý do sửa đổi PO trước khi gửi duyệt.");

        var now = DateTime.UtcNow;
        revision.Status = PurchaseOrderRevisionStatuses.PendingL1;
        revision.SubmittedAt = now;
        revision.L1ApprovedById = null;
        revision.L1ApprovedByName = null;
        revision.L1ApprovedAt = null;
        revision.L2ApprovedById = null;
        revision.L2ApprovedByName = null;
        revision.L2ApprovedAt = null;
        revision.RejectedById = null;
        revision.RejectedByName = null;
        revision.RejectedAt = null;
        revision.RejectReason = null;
        revision.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoSubmitted,
            $"Gửi duyệt bản sửa đổi v{revision.RevisionNumber} cho đơn đặt hàng [{trimmed}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: trimmed), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToRevisionDto(revision, sortPlan);
    }

    public async Task<PurchaseOrderRevisionDto?> ApproveRevisionL1Async(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(trimmed, ct)) return null;

        var revision = await db.PurchaseOrderRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PoCode == trimmed, ct);
        if (revision is null) return null;

        if (!string.Equals(revision.Status, PurchaseOrderRevisionStatuses.PendingL1, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Bản sửa đổi PO không đang chờ duyệt cấp 1.");

        var now = DateTime.UtcNow;
        revision.Status = PurchaseOrderRevisionStatuses.PendingL2;
        revision.L1ApprovedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        revision.L1ApprovedByName = CurrentActorName();
        revision.L1ApprovedAt = now;
        revision.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoApprovedL1,
            $"Duyệt cấp 1 bản sửa đổi v{revision.RevisionNumber} cho đơn đặt hàng [{trimmed}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: trimmed), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToRevisionDto(revision, sortPlan);
    }

    public async Task<PurchaseOrderRevisionDto?> ApproveRevisionL2Async(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(trimmed, ct)) return null;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
                .ThenInclude(i => i.PlanLine)
            .Include(o => o.Plan)
                .ThenInclude(p => p!.Lines)
            .FirstOrDefaultAsync(o => o.Code == trimmed, ct);
        if (order is null) return null;

        var revision = await db.PurchaseOrderRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PoCode == order.Code, ct);
        if (revision is null) return null;

        if (!string.Equals(revision.Status, PurchaseOrderRevisionStatuses.PendingL2, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Bản sửa đổi PO không đang chờ duyệt cấp 2.");

        EnsureOrderAllowsRevision(order);

        var revLines = DeserializeRevisionLines(revision.LinesJson);
        var activeReqLines = revLines
            .Where(l => !string.Equals(l.ChangeType, PurchaseOrderRevisionChangeTypes.Removed, StringComparison.OrdinalIgnoreCase))
            .Select(l => new UpdatePurchaseOrderRevisionLineRequest(
                l.PoItemId,
                l.PlanLineId,
                l.Ordered,
                l.PoPrice,
                l.ExpectedDeliveryDate,
                l.Note,
                l.WarrantyMonths,
                string.IsNullOrWhiteSpace(l.WarrantyAnchorType) ? "delivery" : l.WarrantyAnchorType,
                l.KgPerUnit,
                l.VatPercent))
            .ToList();

        if (activeReqLines.Count == 0)
            throw new PurchasingConflictException("Bản sửa đổi PO phải còn ít nhất một dòng hiệu lực.");

        var plan = order.Plan ?? await RequirePlanAsync(order.PlanCode, ct);
        var validatedLines = await ValidateAndBuildRevisionLinesAsync(order, plan, activeReqLines, ct);

        var newTotalAmount = Math.Round(
            validatedLines
                .Where(l => !string.Equals(l.ChangeType, PurchaseOrderRevisionChangeTypes.Removed, StringComparison.OrdinalIgnoreCase))
                .Sum(l => l.LineAmount),
            2);

        var totalPaidAmount = await db.PurchasePayments.AsNoTracking()
            .Where(p => p.PoCode == order.Code && p.Status != PurchasePaymentStatuses.Cancelled)
            .SumAsync(p => p.PreVatAmount > 0 ? p.PreVatAmount : p.Amount, ct);

        if (newTotalAmount < totalPaidAmount - 0.01m)
            throw new PurchasingConflictException(
                $"Tổng tiền sau sửa đổi ({newTotalAmount:N0}) nhỏ hơn số tiền đã đề nghị/thanh toán ({totalPaidAmount:N0}).");

        var isPlaced = string.Equals(
            order.OrderPlacementStatus,
            PurchaseOrderPlacementStatuses.Placed,
            StringComparison.OrdinalIgnoreCase);

        var planLinesById = plan.Lines.ToDictionary(l => l.Id);
        var existingItemsById = order.Items.ToDictionary(i => i.Id);
        var affectedPlanLineIds = new HashSet<int>();
        var addedItemMap = new List<(int Index, PurchaseOrderItem Entity)>();

        if (revision.OrderDate.HasValue)
        {
            order.OrderDate = revision.OrderDate.Value;
            order.PaymentDueDate = order.OrderDate.AddDays(order.SupplierPaymentTermsDays);
        }
        order.Note = revision.Note;

        for (var idx = 0; idx < validatedLines.Count; idx++)
        {
            var revLine = validatedLines[idx];

            if (string.Equals(revLine.ChangeType, PurchaseOrderRevisionChangeTypes.Removed, StringComparison.OrdinalIgnoreCase))
            {
                if (revLine.PoItemId is int removeId && existingItemsById.TryGetValue(removeId, out var removeItem))
                {
                    if (isPlaced && removeItem.PlanLineId is int rmPlanLineId && planLinesById.TryGetValue(rmPlanLineId, out var rmPlanLine))
                    {
                        rmPlanLine.OrderedQty = Math.Max(0m, rmPlanLine.OrderedQty - removeItem.Ordered);
                        rmPlanLine.PurchaseStatus = ResolvePurchaseStatus(rmPlanLine);
                        affectedPlanLineIds.Add(rmPlanLineId);
                    }

                    order.Items.Remove(removeItem);
                    db.PurchaseOrderItems.Remove(removeItem);
                }
                continue;
            }

            if (revLine.PoItemId is int existingId && existingItemsById.TryGetValue(existingId, out var existingItem))
            {
                var oldQty = existingItem.Ordered;
                var delta = revLine.Ordered - oldQty;

                existingItem.Ordered = revLine.Ordered;
                existingItem.PoPrice = revLine.PoPrice;
                existingItem.VatPercent = Math.Round(revLine.VatPercent, 2, MidpointRounding.AwayFromZero);
                existingItem.KgPerUnit = revLine.KgPerUnit;
                existingItem.ExpectedDeliveryDate = revLine.ExpectedDeliveryDate;
                existingItem.Note = revLine.Note;
                existingItem.WarrantyMonths = Math.Clamp(revLine.WarrantyMonths, 0, 120);
                existingItem.WarrantyAnchorType = NormalizeWarrantyAnchor(revLine.WarrantyAnchorType);

                if (isPlaced && delta != 0m && existingItem.PlanLineId is int plId && planLinesById.TryGetValue(plId, out var pl))
                {
                    pl.OrderedQty = Math.Max(0m, pl.OrderedQty + delta);
                    pl.PurchaseStatus = ResolvePurchaseStatus(pl);
                    affectedPlanLineIds.Add(plId);
                }
                else if (isPlaced && existingItem.PlanLineId is int pricePlId && revLine.PoPrice != revLine.PrevPoPrice)
                {
                    affectedPlanLineIds.Add(pricePlId);
                }
            }
            else
            {
                var newItem = new PurchaseOrderItem
                {
                    PoCode = order.Code,
                    PlanLineId = revLine.PlanLineId,
                    MaterialCode = revLine.MaterialCode,
                    Sku = revLine.Sku,
                    Name = revLine.Name,
                    Spec = revLine.Spec,
                    Unit = revLine.Unit,
                    KgPerUnit = revLine.KgPerUnit,
                    Ordered = revLine.Ordered,
                    Received = 0m,
                    Defected = 0m,
                    AcceptedServiceQty = 0m,
                    PoPrice = revLine.PoPrice,
                    VatPercent = Math.Round(revLine.VatPercent, 2, MidpointRounding.AwayFromZero),
                    EstPrice = revLine.EstPrice,
                    ExpectedDeliveryDate = revLine.ExpectedDeliveryDate,
                    Note = revLine.Note,
                    WarrantyMonths = Math.Clamp(revLine.WarrantyMonths, 0, 120),
                    WarrantyAnchorType = NormalizeWarrantyAnchor(revLine.WarrantyAnchorType),
                    PlanLine = revLine.PlanLineId is int newPlId && planLinesById.TryGetValue(newPlId, out var matchedPl)
                        ? matchedPl
                        : null,
                };
                order.Items.Add(newItem);
                addedItemMap.Add((idx, newItem));

                if (isPlaced && newItem.PlanLineId is int addedPlId && planLinesById.TryGetValue(addedPlId, out var addedPl))
                {
                    addedPl.OrderedQty += newItem.Ordered;
                    addedPl.OrderedDate ??= order.OrderDate;
                    addedPl.PurchaseStatus = ResolvePurchaseStatus(addedPl);
                    if (string.IsNullOrWhiteSpace(addedPl.PurchaseSupplierName))
                        addedPl.PurchaseSupplierName = order.SupplierNameSnapshot;
                    affectedPlanLineIds.Add(addedPlId);
                }
            }
        }

        if (isPlaced && affectedPlanLineIds.Count > 0)
        {
            await RecalculatePlanLinePurchasePricingAsync(
                affectedPlanLineIds,
                planLinesById,
                excludePoCode: order.Code,
                includeItems: order.Items,
                ct);

            await PurchasePlanService.SyncOpenRevisionLinesAsync(
                db,
                affectedPlanLineIds.Where(planLinesById.ContainsKey).Select(id => planLinesById[id]).ToList(),
                ct);

            planService.RecalcTotals(plan);
        }

        var now = DateTime.UtcNow;
        var actorId = CreatedByResolver.ResolveId(currentUser);
        var actorName = CreatedByResolver.Resolve(currentUser);

        order.TotalAmount = newTotalAmount;
        order.DeliveryStatus = PurchaseOrderReceiptService.ResolveDeliveryStatus(order.Items);
        order.CurrentRevisionNumber = revision.RevisionNumber;
        order.UpdatedAt = now;

        var priorApproved = await db.PurchaseOrderRevisions
            .Where(r => r.PoCode == order.Code
                        && r.Id != revision.Id
                        && r.Status == PurchaseOrderRevisionStatuses.Approved)
            .ToListAsync(ct);
        foreach (var prev in priorApproved)
        {
            prev.Status = PurchaseOrderRevisionStatuses.Superseded;
            prev.UpdatedAt = now;
        }

        revision.Status = PurchaseOrderRevisionStatuses.Approved;
        revision.L2ApprovedById = actorId;
        revision.L2ApprovedByName = actorName;
        revision.L2ApprovedAt = now;
        revision.TotalAmount = newTotalAmount;
        revision.UpdatedAt = now;

        await db.SaveChangesAsync(ct);

        if (addedItemMap.Count > 0)
        {
            foreach (var (idx, entity) in addedItemMap)
            {
                validatedLines[idx] = validatedLines[idx] with { PoItemId = entity.Id };
            }
        }
        revision.LinesJson = JsonSerializer.Serialize(validatedLines, RevisionJsonOptions);
        await db.SaveChangesAsync(ct);

        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoApprovedL2,
            $"Duyệt cấp 2 & áp dụng bản sửa đổi v{revision.RevisionNumber} cho đơn đặt hàng [{order.Code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: order.Code), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToRevisionDto(revision, sortPlan);
    }

    public async Task<PurchaseOrderRevisionDto?> RejectRevisionAsync(
        string code, int revisionId, string? reason, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(trimmed, ct)) return null;

        var revision = await db.PurchaseOrderRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PoCode == trimmed, ct);
        if (revision is null) return null;

        var isPending = revision.Status is PurchaseOrderRevisionStatuses.PendingL1
            or PurchaseOrderRevisionStatuses.PendingL2;
        if (!isPending)
            throw new PurchasingConflictException("Chỉ từ chối được bản sửa đổi đang chờ duyệt cấp 1 hoặc cấp 2.");

        var now = DateTime.UtcNow;
        revision.Status = PurchaseOrderRevisionStatuses.Rejected;
        revision.RejectedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        revision.RejectedByName = CurrentActorName();
        revision.RejectedAt = now;
        revision.RejectReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        revision.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoRejected,
            $"Từ chối bản sửa đổi v{revision.RevisionNumber} cho đơn đặt hàng [{trimmed}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: trimmed), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToRevisionDto(revision, sortPlan);
    }

    public async Task<bool> DeleteRevisionAsync(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        var revision = await db.PurchaseOrderRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PoCode == trimmed, ct);
        if (revision is null) return false;

        var canDelete = revision.Status is PurchaseOrderRevisionStatuses.Draft
            or PurchaseOrderRevisionStatuses.Rejected;
        if (!canDelete)
            throw new PurchasingConflictException("Chỉ xóa được bản sửa đổi ở trạng thái nháp hoặc bị từ chối.");

        db.PurchaseOrderRevisions.Remove(revision);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static void EnsureOrderAllowsRevision(PurchaseOrder order)
    {
        if (string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Không thể sửa đổi PO đã hủy.");

        if (!string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ tạo/áp dụng bản sửa đổi cho PO đã duyệt.");

        var isClosed = string.Equals(order.DeliveryStatus, PurchaseOrderDeliveryStatuses.Complete, StringComparison.OrdinalIgnoreCase)
            && string.Equals(order.PaymentStatus, PurchaseOrderPaymentStatuses.Paid, StringComparison.OrdinalIgnoreCase);
        if (isClosed)
            throw new PurchasingConflictException("PO đã giao đủ và thanh toán đủ, không thể sửa đổi.");
    }

    private async Task<List<PurchaseOrderRevisionLineDto>> ValidateAndBuildRevisionLinesAsync(
        PurchaseOrder order,
        PurchasePlan plan,
        IReadOnlyList<UpdatePurchaseOrderRevisionLineRequest> requestLines,
        CancellationToken ct)
    {
        var existingById = order.Items.ToDictionary(i => i.Id);
        var planLinesById = plan.Lines.ToDictionary(l => l.Id);
        var existingItemIds = existingById.Keys.ToList();

        var reqExistingIds = requestLines
            .Where(l => l.PoItemId.HasValue)
            .Select(l => l.PoItemId!.Value)
            .ToList();
        if (reqExistingIds.GroupBy(id => id).Any(g => g.Count() > 1))
            throw new PurchasingConflictException("Mỗi dòng PO chỉ được xuất hiện một lần trong bản sửa đổi.");

        foreach (var id in reqExistingIds)
        {
            if (!existingById.ContainsKey(id))
                throw new PurchasingConflictException($"Không tìm thấy dòng PO #{id} trên đơn {order.Code}.");
        }

        var reqPlanLineIds = requestLines
            .Select(l =>
            {
                if (l.PoItemId is int eid && existingById.TryGetValue(eid, out var exItem))
                    return l.PlanLineId ?? exItem.PlanLineId;
                return l.PlanLineId;
            })
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToList();

        if (reqPlanLineIds.GroupBy(id => id).Any(g => g.Count() > 1))
            throw new PurchasingConflictException("Mỗi dòng KHMH chỉ được xuất hiện một lần trong bản sửa đổi PO.");

        var isPlaced = string.Equals(
            order.OrderPlacementStatus,
            PurchaseOrderPlacementStatuses.Placed,
            StringComparison.OrdinalIgnoreCase);

        Dictionary<int, decimal> pendingOtherByLineId = [];
        if (!isPlaced && reqPlanLineIds.Count > 0)
        {
            pendingOtherByLineId = await db.PurchaseOrderItems.AsNoTracking()
                .Where(i => i.PlanLineId.HasValue && reqPlanLineIds.Contains(i.PlanLineId.Value))
                .Where(i => i.PoCode != order.Code)
                .Where(i => i.PurchaseOrder.OrderPlacementStatus != PurchaseOrderPlacementStatuses.Placed
                            && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled
                            && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Rejected)
                .GroupBy(i => i.PlanLineId!.Value)
                .Select(g => new { LineId = g.Key, Qty = g.Sum(x => x.Ordered) })
                .ToDictionaryAsync(x => x.LineId, x => x.Qty, ct);
        }

        var warrantyItemIds = existingItemIds.Count == 0
            ? new HashSet<int>()
            : (await db.PurchaseWarranties.AsNoTracking()
                .Where(w => w.PoCode == order.Code && existingItemIds.Contains(w.PoItemId))
                .Select(w => w.PoItemId)
                .Distinct()
                .ToListAsync(ct)).ToHashSet();

        var defectItemIds = existingItemIds.Count == 0
            ? new HashSet<int>()
            : (await db.PurchaseDefectItems.AsNoTracking()
                .Where(d => existingItemIds.Contains(d.PoItemId))
                .Select(d => d.PoItemId)
                .Distinct()
                .ToListAsync(ct)).ToHashSet();

        Dictionary<string, Material>? materialsByName = null;
        Dictionary<string, Material>? materialsByCode = null;

        var result = new List<PurchaseOrderRevisionLineDto>();
        var keptExistingIds = new HashSet<int>();

        foreach (var reqLine in requestLines)
        {
            if (reqLine.Qty <= 0)
                throw new PurchasingConflictException("Số lượng dòng PO sửa đổi phải lớn hơn 0.");
            if (reqLine.UnitPrice < 0)
                throw new PurchasingConflictException("Đơn giá dòng PO sửa đổi không được âm.");
            if (reqLine.VatPercent is < 0m or > 100m)
                throw new PurchasingConflictException("Thuế suất VAT dòng PO sửa đổi phải từ 0% đến 100%.");

            var vatPercent = Math.Round(reqLine.VatPercent, 2, MidpointRounding.AwayFromZero);
            var warrantyMonths = Math.Clamp(reqLine.WarrantyMonths, 0, 120);
            var warrantyAnchor = NormalizeWarrantyAnchor(reqLine.WarrantyAnchorType);
            var note = string.IsNullOrWhiteSpace(reqLine.Note) ? null : reqLine.Note.Trim();

            if (reqLine.PoItemId is int existingId)
            {
                keptExistingIds.Add(existingId);
                var item = existingById[existingId];

                if (reqLine.Qty < item.Received)
                    throw new PurchasingConflictException(
                        $"Dòng '{item.Name}': số lượng sửa đổi ({reqLine.Qty:0.##}) không được nhỏ hơn SL đã nhận ({item.Received:0.##}).");
                if (reqLine.Qty < item.AcceptedServiceQty)
                    throw new PurchasingConflictException(
                        $"Dòng '{item.Name}': số lượng sửa đổi ({reqLine.Qty:0.##}) không được nhỏ hơn SL đã nghiệm thu ({item.AcceptedServiceQty:0.##}).");

                var resolvedPlanLineId = item.PlanLineId ?? reqLine.PlanLineId;
                if (resolvedPlanLineId is int plId && planLinesById.TryGetValue(plId, out var planLine))
                {
                    if (isPlaced)
                    {
                        var delta = reqLine.Qty - item.Ordered;
                        if (delta > 0m && delta > planLine.RemainingOrderableQty)
                            throw new PurchasingConflictException(
                                $"Dòng '{item.Name}': phần tăng thêm ({delta:0.##}) vượt phần còn lại trên KHMH ({planLine.RemainingOrderableQty:0.##}).");
                    }
                    else
                    {
                        var pending = pendingOtherByLineId.GetValueOrDefault(plId, 0m);
                        var remaining = Math.Max(0m, planLine.RemainingOrderableQty - pending);
                        if (reqLine.Qty > remaining)
                            throw new PurchasingConflictException(
                                $"Dòng '{item.Name}': số lượng ({reqLine.Qty:0.##}) vượt phần còn lại trên KHMH ({remaining:0.##}).");
                    }
                }

                var kgPerUnit = reqLine.KgPerUnit is > 0m ? reqLine.KgPerUnit : item.KgPerUnit;
                var prevAmount = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
                var newAmount = PurchasingMapper.ComputePoLineAmount(reqLine.Qty, reqLine.UnitPrice, kgPerUnit);
                var lineVatAmount = PurchasingMapper.ComputeLineVatAmount(newAmount, vatPercent);
                var lineTotalAfterVat = Math.Round(newAmount + lineVatAmount, 2);

                var isModified = item.Ordered != reqLine.Qty
                    || item.PoPrice != reqLine.UnitPrice
                    || item.VatPercent != vatPercent
                    || item.KgPerUnit != kgPerUnit
                    || item.ExpectedDeliveryDate != reqLine.ExpectedDeliveryDate
                    || item.WarrantyMonths != warrantyMonths
                    || !string.Equals(NormalizeWarrantyAnchor(item.WarrantyAnchorType), warrantyAnchor, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(item.Note ?? string.Empty, note ?? string.Empty, StringComparison.Ordinal);

                result.Add(new PurchaseOrderRevisionLineDto(
                    PoItemId: item.Id,
                    PlanLineId: resolvedPlanLineId,
                    MaterialCode: item.MaterialCode,
                    Sku: item.Sku,
                    Name: item.Name,
                    Spec: item.Spec,
                    Unit: item.Unit,
                    Ordered: reqLine.Qty,
                    Received: item.Received,
                    Defected: item.Defected,
                    AcceptedServiceQty: item.AcceptedServiceQty,
                    PoPrice: reqLine.UnitPrice,
                    EstPrice: item.EstPrice,
                    KgPerUnit: kgPerUnit,
                    ExpectedDeliveryDate: reqLine.ExpectedDeliveryDate,
                    WarrantyMonths: warrantyMonths,
                    WarrantyAnchorType: warrantyAnchor,
                    Note: note,
                    LineAmount: newAmount,
                    PrevOrdered: item.Ordered,
                    PrevPoPrice: item.PoPrice,
                    PrevLineAmount: prevAmount,
                    ChangeType: isModified
                        ? PurchaseOrderRevisionChangeTypes.Modified
                        : PurchaseOrderRevisionChangeTypes.Unchanged,
                    VatPercent: vatPercent,
                    VatAmount: lineVatAmount,
                    TotalAfterVat: lineTotalAfterVat,
                    PrevVatPercent: item.VatPercent));
            }
            else
            {
                if (reqLine.PlanLineId is not int planLineId || !planLinesById.TryGetValue(planLineId, out var planLine))
                    throw new PurchasingConflictException("Dòng thêm mới phải gắn với một dòng hợp lệ của KHMH hiện tại.");

                if (isPlaced)
                {
                    if (reqLine.Qty > planLine.RemainingOrderableQty)
                        throw new PurchasingConflictException(
                            $"Dòng thêm mới '{planLine.ProductName}': số lượng ({reqLine.Qty:0.##}) vượt phần còn lại trên KHMH ({planLine.RemainingOrderableQty:0.##}).");
                }
                else
                {
                    var pending = pendingOtherByLineId.GetValueOrDefault(planLineId, 0m);
                    var remaining = Math.Max(0m, planLine.RemainingOrderableQty - pending);
                    if (reqLine.Qty > remaining)
                        throw new PurchasingConflictException(
                            $"Dòng thêm mới '{planLine.ProductName}': số lượng ({reqLine.Qty:0.##}) vượt phần còn lại trên KHMH ({remaining:0.##}).");
                }

                string? materialCode = null;
                string sku;
                if (planLine.LineType is PurchasePlanLineTypes.Service or PurchasePlanLineTypes.Expense)
                {
                    sku = !string.IsNullOrWhiteSpace(planLine.MaterialCode)
                        ? planLine.MaterialCode
                        : (planLine.Category ?? "SERVICE");
                }
                else
                {
                    if (materialsByName is null || materialsByCode is null)
                    {
                        var mats = await db.Materials.AsNoTracking().Where(m => m.IsActive).ToListAsync(ct);
                        (materialsByName, materialsByCode) = BuildMaterialLookups(mats);
                    }
                    var material = ResolveMaterialFromPlanLine(planLine, materialsByName, materialsByCode);
                    materialCode = material.MaterialCode;
                    sku = material.MaterialCode;
                }

                var kgPerUnit = reqLine.KgPerUnit is > 0m
                    ? reqLine.KgPerUnit
                    : PurchasingMapper.ResolvePlanLineKgPerUnit(planLine);
                var newAmount = PurchasingMapper.ComputePoLineAmount(reqLine.Qty, reqLine.UnitPrice, kgPerUnit);
                var lineVatAmount = PurchasingMapper.ComputeLineVatAmount(newAmount, vatPercent);
                var lineTotalAfterVat = Math.Round(newAmount + lineVatAmount, 2);

                result.Add(new PurchaseOrderRevisionLineDto(
                    PoItemId: null,
                    PlanLineId: planLine.Id,
                    MaterialCode: materialCode,
                    Sku: sku,
                    Name: planLine.ProductName,
                    Spec: planLine.Spec,
                    Unit: planLine.Unit,
                    Ordered: reqLine.Qty,
                    Received: 0m,
                    Defected: 0m,
                    AcceptedServiceQty: 0m,
                    PoPrice: reqLine.UnitPrice,
                    EstPrice: ResolvePlanLineEstPrice(planLine),
                    KgPerUnit: kgPerUnit,
                    ExpectedDeliveryDate: reqLine.ExpectedDeliveryDate,
                    WarrantyMonths: warrantyMonths,
                    WarrantyAnchorType: warrantyAnchor,
                    Note: note,
                    LineAmount: newAmount,
                    PrevOrdered: null,
                    PrevPoPrice: null,
                    PrevLineAmount: null,
                    ChangeType: PurchaseOrderRevisionChangeTypes.Added,
                    VatPercent: vatPercent,
                    VatAmount: lineVatAmount,
                    TotalAfterVat: lineTotalAfterVat,
                    PrevVatPercent: null));
            }
        }

        // Any existing PoItemId omitted from requestLines is marked removed.
        foreach (var item in order.Items)
        {
            if (keptExistingIds.Contains(item.Id))
                continue;

            if (item.Received > 0 || item.Defected > 0 || item.AcceptedServiceQty > 0)
                throw new PurchasingConflictException(
                    $"Không thể xóa dòng '{item.Name}' vì đã phát sinh giao nhận/hàng lỗi/nghiệm thu.");

            if (warrantyItemIds.Contains(item.Id))
                throw new PurchasingConflictException(
                    $"Không thể xóa dòng '{item.Name}' vì đã phát sinh hồ sơ bảo hành.");

            if (defectItemIds.Contains(item.Id))
                throw new PurchasingConflictException(
                    $"Không thể xóa dòng '{item.Name}' vì đã phát sinh phiếu hàng lỗi.");

            var prevAmount = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
            result.Add(new PurchaseOrderRevisionLineDto(
                PoItemId: item.Id,
                PlanLineId: item.PlanLineId,
                MaterialCode: item.MaterialCode,
                Sku: item.Sku,
                Name: item.Name,
                Spec: item.Spec,
                Unit: item.Unit,
                Ordered: 0m,
                Received: item.Received,
                Defected: item.Defected,
                AcceptedServiceQty: item.AcceptedServiceQty,
                PoPrice: item.PoPrice,
                EstPrice: item.EstPrice,
                KgPerUnit: item.KgPerUnit,
                ExpectedDeliveryDate: item.ExpectedDeliveryDate,
                WarrantyMonths: item.WarrantyMonths,
                WarrantyAnchorType: string.IsNullOrWhiteSpace(item.WarrantyAnchorType) ? "delivery" : item.WarrantyAnchorType,
                Note: item.Note,
                LineAmount: 0m,
                PrevOrdered: item.Ordered,
                PrevPoPrice: item.PoPrice,
                PrevLineAmount: prevAmount,
                ChangeType: PurchaseOrderRevisionChangeTypes.Removed,
                VatPercent: item.VatPercent,
                VatAmount: 0m,
                TotalAfterVat: 0m,
                PrevVatPercent: item.VatPercent));
        }

        return result;
    }

    private static List<PurchaseOrderRevisionLineDto> BuildBaselineLines(IEnumerable<PurchaseOrderItem> items) =>
        items.Select(i =>
        {
            var lineAmount = PurchasingMapper.ComputePoLineAmount(i.Ordered, i.PoPrice, i.KgPerUnit);
            var lineVatAmount = PurchasingMapper.ComputeLineVatAmount(lineAmount, i.VatPercent);
            var lineTotalAfterVat = Math.Round(lineAmount + lineVatAmount, 2);
            return new PurchaseOrderRevisionLineDto(
                PoItemId: i.Id,
                PlanLineId: i.PlanLineId,
                MaterialCode: i.MaterialCode,
                Sku: i.Sku,
                Name: i.Name,
                Spec: i.Spec,
                Unit: i.Unit,
                Ordered: i.Ordered,
                Received: i.Received,
                Defected: i.Defected,
                AcceptedServiceQty: i.AcceptedServiceQty,
                PoPrice: i.PoPrice,
                EstPrice: i.EstPrice,
                KgPerUnit: i.KgPerUnit,
                ExpectedDeliveryDate: i.ExpectedDeliveryDate,
                WarrantyMonths: i.WarrantyMonths,
                WarrantyAnchorType: string.IsNullOrWhiteSpace(i.WarrantyAnchorType) ? "delivery" : i.WarrantyAnchorType,
                Note: i.Note,
                LineAmount: lineAmount,
                PrevOrdered: i.Ordered,
                PrevPoPrice: i.PoPrice,
                PrevLineAmount: lineAmount,
                ChangeType: PurchaseOrderRevisionChangeTypes.Unchanged,
                VatPercent: i.VatPercent,
                VatAmount: lineVatAmount,
                TotalAfterVat: lineTotalAfterVat,
                PrevVatPercent: i.VatPercent);
        }).ToList();

    private static List<PurchaseOrderRevisionLineDto> DeserializeRevisionLines(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<PurchaseOrderRevisionLineDto>>(json, RevisionJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            throw new PurchasingConflictException("Dữ liệu chi tiết dòng bản sửa đổi PO không hợp lệ.");
        }
    }

    private static PurchaseOrderRevisionDto ToRevisionDto(
        PurchaseOrderRevision r,
        MaterialSortOrderPlan? sortPlan = null)
    {
        var lines = DeserializeRevisionLines(r.LinesJson);
        if (sortPlan is { HasActiveRules: true })
        {
            lines = sortPlan.Sort(
                lines,
                l => l.MaterialCode ?? l.Sku,
                l => MaterialSortOrderPlan.IsNonMaterialLine(null, l.MaterialCode ?? l.Sku));
        }

        var vatAmount = Math.Round(
            lines
                .Where(l => !string.Equals(l.ChangeType, PurchaseOrderRevisionChangeTypes.Removed, StringComparison.OrdinalIgnoreCase))
                .Sum(l => l.VatAmount),
            2);
        var totalAfterVat = Math.Round(r.TotalAmount + vatAmount, 2);

        return new(
            r.Id,
            r.PoCode,
            r.RevisionNumber,
            r.Status,
            r.Reason,
            r.OrderDate,
            r.Note,
            r.TotalAmount,
            r.PreviousTotalAmount,
            lines,
            r.CreatedById,
            r.CreatedByName,
            r.CreatedAt,
            r.SubmittedAt,
            r.L1ApprovedById,
            r.L1ApprovedByName,
            r.L1ApprovedAt,
            r.L2ApprovedById,
            r.L2ApprovedByName,
            r.L2ApprovedAt,
            r.RejectedById,
            r.RejectedByName,
            r.RejectedAt,
            r.RejectReason,
            r.UpdatedAt,
            vatAmount,
            totalAfterVat);
    }
}
