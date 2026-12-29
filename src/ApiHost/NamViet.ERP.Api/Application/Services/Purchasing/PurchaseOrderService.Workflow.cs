using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;
using System.Text.Json;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Time;
using FluentValidation;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public sealed partial class PurchaseOrderService
{
    public async Task<PurchaseOrderDetailDto> CreateAsync(
        CreatePurchaseOrderRequest request, CancellationToken ct = default)
    {
        await createValidator.ValidateAndThrowAsync(request, ct);

        if (request.Lines is null || request.Lines.Count == 0)
            throw new PurchasingConflictException("PO phải có ít nhất một dòng.");
        var maxInstallments = (await InstallmentSettings.GetAsync(ct)).MaxInstallments;
        var installmentSpecs = BuildInstallmentSpecs(request.InstallmentCount, request.Installments, maxInstallments);

        var planCode = request.PlanCode?.Trim()
            ?? throw new PurchasingConflictException("PlanCode là bắt buộc.");

        EnsureUniquePlanLines(request.Lines);
        // Hold the plan lock while checking AND reserving its unplaced quantities.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{planCode}", ct);

        var plan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == planCode, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy KHMH {planCode}.");

        if (!PurchasePlanStatuses.CanCreatePurchaseOrder(plan.Status))
            throw new PurchasingConflictException(
                "Chỉ tạo PO từ phiếu đã duyệt đủ 2 cấp (Trưởng cung ứng → Sếp).");

        if (string.Equals(plan.Status, PurchasePlanStatuses.Closed, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("KHMH đã đóng, không thể tạo PO.");

        var supplier = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == request.SupplierId, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy nhà cung cấp #{request.SupplierId}.");
        EnsureSupplierCanPlaceOrder(supplier);

        var lineIds = request.Lines.Select(l => l.PlanLineId).Distinct().ToList();
        var planLines = plan.Lines.Where(l => lineIds.Contains(l.Id)).ToDictionary(l => l.Id);
        if (planLines.Count != lineIds.Count)
            throw new PurchasingConflictException("Một hoặc nhiều dòng không thuộc KHMH đã chọn.");

        var pendingByLineId = await db.PurchaseOrderItems.AsNoTracking()
            .Where(i => i.PlanLineId.HasValue && lineIds.Contains(i.PlanLineId.Value))
            .Where(i => i.PurchaseOrder.OrderPlacementStatus != PurchaseOrderPlacementStatuses.Placed
                        && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled
                        && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Rejected)
            .GroupBy(i => i.PlanLineId!.Value)
            .Select(g => new { LineId = g.Key, Qty = g.Sum(x => x.Ordered) })
            .ToDictionaryAsync(x => x.LineId, x => x.Qty, ct);

        foreach (var reqLine in request.Lines)
        {
            var planLine = planLines[reqLine.PlanLineId];
            ValidateSupplierMatch(planLine, supplier);
            if (reqLine.Qty <= 0)
                throw new PurchasingConflictException($"Số lượng dòng {planLine.LineNo} phải > 0.");

            var pending = pendingByLineId.GetValueOrDefault(planLine.Id, 0m);
            var remaining = Math.Max(0m, planLine.RemainingOrderableQty - pending);
            if (reqLine.Qty > remaining)
                throw new PurchasingConflictException(
                    $"Số lượng dòng {planLine.LineNo} vượt phần còn lại ({remaining}).");
            if (reqLine.UnitPrice < 0)
                throw new PurchasingConflictException($"Đơn giá dòng {planLine.LineNo} không hợp lệ.");
            if (reqLine.VatPercent is < 0m or > 100m)
                throw new PurchasingConflictException($"Thuế suất VAT dòng {planLine.LineNo} phải từ 0% đến 100%.");
        }

        await TicketCodeAllocator.AcquireNamedLockAsync(db, "pur_po_code", ct);

        var targetScope = PurchaseTargetScopes.Normalize(plan.TargetScope);
        var targetWarehouseId = targetScope == PurchaseTargetScopes.Factory
            ? (!string.IsNullOrWhiteSpace(plan.TargetWarehouseId)
                ? plan.TargetWarehouseId
                : await Inventory.GetFactoryWarehouseIdAsync(ct))
            : plan.TargetWarehouseId;

        var code = await codeGenerator.NextAsync(targetScope, ct);
        var orderDate = request.OrderDate ?? VietnamClock.Today;
        var terms = supplier.MaxDebtDays > 0 ? supplier.MaxDebtDays : 30;
        var now = DateTime.UtcNow;

        var order = new PurchaseOrder
        {
            Code = code,
            PlanCode = plan.Code,
            ProjectCode = plan.ProjectCode,
            TargetScope = targetScope,
            TargetWarehouseId = targetWarehouseId,
            SupplierId = supplier.Id,
            OrderDate = orderDate,
            ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced,
            DeliveryStatus = PurchaseOrderDeliveryStatuses.None,
            PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            PaymentWarning = false,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            SupplierPaymentTermsDays = terms,
            SupplierNameSnapshot = supplier.SupplierName,
            PaymentDueDate = orderDate.AddDays(terms),
            CreatedById = currentUser.IsAuthenticated ? currentUser.Id : null,
            CreatedByName = currentUser.IsAuthenticated ? currentUser.Name : null,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var materialsByName = await db.Materials.AsNoTracking()
            .Where(m => m.IsActive)
            .ToListAsync(ct);
        var (byName, byCode) = BuildMaterialLookups(materialsByName);

        foreach (var reqLine in request.Lines)
        {
            var planLine = planLines[reqLine.PlanLineId];
            if (planLine.LineType is PurchasePlanLineTypes.Service or PurchasePlanLineTypes.Expense)
            {
                order.Items.Add(new PurchaseOrderItem
                {
                    PoCode = code,
                    PlanLineId = planLine.Id,
                    MaterialCode = null,
                    Sku = !string.IsNullOrWhiteSpace(planLine.MaterialCode) ? planLine.MaterialCode : (planLine.Category ?? "SERVICE"),
                    Name = planLine.ProductName,
                    Spec = planLine.Spec,
                    Unit = planLine.Unit,
                    KgPerUnit = reqLine.KgPerUnit is > 0m ? reqLine.KgPerUnit : PurchasingMapper.ResolvePlanLineKgPerUnit(planLine),
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    VatPercent = Math.Round(reqLine.VatPercent, 2, MidpointRounding.AwayFromZero),
                    EstPrice = ResolvePlanLineEstPrice(planLine),
                    ExpectedDeliveryDate = reqLine.ExpectedDeliveryDate,
                    Note = string.IsNullOrWhiteSpace(reqLine.Note) ? null : reqLine.Note.Trim(),
                    WarrantyMonths = Math.Clamp(reqLine.WarrantyMonths, 0, 120),
                    WarrantyAnchorType = NormalizeWarrantyAnchor(reqLine.WarrantyAnchorType),
                });
            }
            else
            {
                var material = ResolveMaterialFromPlanLine(planLine, byName, byCode);
                order.Items.Add(new PurchaseOrderItem
                {
                    PoCode = code,
                    PlanLineId = planLine.Id,
                    MaterialCode = material.MaterialCode,
                    Sku = material.MaterialCode,
                    Name = planLine.ProductName,
                    Spec = planLine.Spec,
                    Unit = planLine.Unit,
                    KgPerUnit = reqLine.KgPerUnit is > 0m ? reqLine.KgPerUnit : PurchasingMapper.ResolvePlanLineKgPerUnit(planLine),
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    VatPercent = Math.Round(reqLine.VatPercent, 2, MidpointRounding.AwayFromZero),
                    EstPrice = ResolvePlanLineEstPrice(planLine),
                    ExpectedDeliveryDate = reqLine.ExpectedDeliveryDate,
                    Note = string.IsNullOrWhiteSpace(reqLine.Note) ? null : reqLine.Note.Trim(),
                    WarrantyMonths = Math.Clamp(reqLine.WarrantyMonths, 0, 120),
                    WarrantyAnchorType = NormalizeWarrantyAnchor(reqLine.WarrantyAnchorType),
                });
            }
        }

        foreach (var spec in installmentSpecs)
        {
            order.Installments.Add(new PurchaseOrderInstallment
            {
                PoCode = code,
                StageNumber = spec.StageNumber,
                Percent = spec.Percent,
                Status = spec.StageNumber == 1
                    ? PurchaseOrderInstallmentStatuses.Open
                    : PurchaseOrderInstallmentStatuses.Locked,
                RequiredDocTypes = JsonSerializer.Serialize(spec.RequiredDocTypes),
            });
        }

        order.TotalAmount = Math.Round(order.Items.Sum(i => PurchasingMapper.ComputePoLineAmount(i.Ordered, i.PoPrice, i.KgPerUnit)), 2);
        db.PurchaseOrders.Add(order);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoCreated,
            $"Tạo đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return (await GetByCodeAsync(code, ct))!;
    }

    public async Task<PurchaseOrderDetailDto?> UpdateAsync(
        string code, UpdatePurchaseOrderRequest request, CancellationToken ct = default)
    {
        await updateValidator.ValidateAndThrowAsync(request, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrderPlanAsync(code, ct)) return null;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .Include(o => o.Installments)
                .ThenInclude(i => i.Documents)
            .Include(o => o.Plan)
                .ThenInclude(p => p!.Lines)
            .FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        var isEditableStatus =
            string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Draft, StringComparison.OrdinalIgnoreCase)
            || string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Rejected, StringComparison.OrdinalIgnoreCase);
        if (!isEditableStatus)
            throw new PurchasingConflictException("Chỉ sửa được PO ở trạng thái draft hoặc bị từ chối.");

        if (request.Lines is null || request.Lines.Count == 0)
            throw new PurchasingConflictException("PO phải có ít nhất một dòng.");
        EnsureUniquePlanLines(request.Lines);
        var replaceInstallments = request.InstallmentCount is not null || request.Installments is not null;
        List<PurchaseOrderInstallmentRequest> installmentSpecs = [];
        if (replaceInstallments)
        {
            var maxInstallments = (await InstallmentSettings.GetAsync(ct)).MaxInstallments;
            installmentSpecs = BuildInstallmentSpecs(request.InstallmentCount, request.Installments, maxInstallments);
        }
        if (replaceInstallments && order.Installments.Any(i =>
                i.Documents.Count > 0 ||
                string.Equals(i.Status, PurchaseOrderInstallmentStatuses.Completed, StringComparison.OrdinalIgnoreCase)))
            throw new PurchasingConflictException(
                "Không thể thay đổi lịch thanh toán đã có tài liệu hoặc đợt đã hoàn tất.");

        var targetSupplierId = request.SupplierId ?? order.SupplierId;
        var supplier = targetSupplierId is int sid
            ? await db.Suppliers.FirstOrDefaultAsync(s => s.Id == sid, ct)
            : null;
        if (supplier is null)
            throw new PurchasingConflictException("PO thiếu nhà cung cấp.");
        if (request.SupplierId is int newSid && newSid != order.SupplierId)
        {
            EnsureSupplierCanPlaceOrder(supplier);
            var terms = supplier.MaxDebtDays > 0 ? supplier.MaxDebtDays : 30;
            order.SupplierId = supplier.Id;
            order.SupplierNameSnapshot = supplier.SupplierName;
            order.SupplierPaymentTermsDays = terms;
            order.PaymentDueDate = (request.OrderDate ?? order.OrderDate).AddDays(terms);
        }

        var plan = order.Plan ?? await RequirePlanAsync(order.PlanCode, ct);
        var planLines = plan.Lines.ToDictionary(l => l.Id);

        var reqLineIds = request.Lines.Select(l => l.PlanLineId).Distinct().ToList();
        var pendingByLineId = await db.PurchaseOrderItems.AsNoTracking()
            .Where(i => i.PlanLineId.HasValue && reqLineIds.Contains(i.PlanLineId.Value))
            .Where(i => i.PoCode != order.Code)
            .Where(i => i.PurchaseOrder.OrderPlacementStatus != PurchaseOrderPlacementStatuses.Placed
                        && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled
                        && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Rejected)
            .GroupBy(i => i.PlanLineId!.Value)
            .Select(g => new { LineId = g.Key, Qty = g.Sum(x => x.Ordered) })
            .ToDictionaryAsync(x => x.LineId, x => x.Qty, ct);

        // Remaining must ignore current PO quantities (draft not yet placed).
        foreach (var reqLine in request.Lines)
        {
            if (!planLines.TryGetValue(reqLine.PlanLineId, out var planLine))
                throw new PurchasingConflictException("Một hoặc nhiều dòng không thuộc KHMH đã chọn.");
            ValidateSupplierMatch(planLine, supplier);
            if (reqLine.Qty <= 0)
                throw new PurchasingConflictException($"Số lượng dòng {planLine.LineNo} phải > 0.");

            var pending = pendingByLineId.GetValueOrDefault(planLine.Id, 0m);
            var remaining = Math.Max(0m, planLine.RemainingOrderableQty - pending);
            if (reqLine.Qty > remaining)
                throw new PurchasingConflictException(
                    $"Số lượng dòng {planLine.LineNo} vượt phần còn lại ({remaining}).");
            if (reqLine.UnitPrice < 0)
                throw new PurchasingConflictException($"Đơn giá dòng {planLine.LineNo} không hợp lệ.");
            if (reqLine.VatPercent is < 0m or > 100m)
                throw new PurchasingConflictException($"Thuế suất VAT dòng {planLine.LineNo} phải từ 0% đến 100%.");
        }

        if (request.Note is not null)
            order.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (request.OrderDate is not null)
        {
            order.OrderDate = request.OrderDate.Value;
            order.PaymentDueDate = order.OrderDate.AddDays(order.SupplierPaymentTermsDays);
        }

        db.PurchaseOrderItems.RemoveRange(order.Items);
        order.Items.Clear();
        var materialsByName = await db.Materials.AsNoTracking()
            .Where(m => m.IsActive)
            .ToListAsync(ct);
        var (byName, byCode) = BuildMaterialLookups(materialsByName);

        foreach (var reqLine in request.Lines)
        {
            var planLine = planLines[reqLine.PlanLineId];
            if (planLine.LineType is PurchasePlanLineTypes.Service or PurchasePlanLineTypes.Expense)
            {
                order.Items.Add(new PurchaseOrderItem
                {
                    PoCode = order.Code,
                    PlanLineId = planLine.Id,
                    MaterialCode = null,
                    Sku = !string.IsNullOrWhiteSpace(planLine.MaterialCode) ? planLine.MaterialCode : (planLine.Category ?? "SERVICE"),
                    Name = planLine.ProductName,
                    Spec = planLine.Spec,
                    Unit = planLine.Unit,
                    KgPerUnit = reqLine.KgPerUnit is > 0m ? reqLine.KgPerUnit : PurchasingMapper.ResolvePlanLineKgPerUnit(planLine),
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    VatPercent = Math.Round(reqLine.VatPercent, 2, MidpointRounding.AwayFromZero),
                    EstPrice = ResolvePlanLineEstPrice(planLine),
                    ExpectedDeliveryDate = reqLine.ExpectedDeliveryDate,
                    Note = string.IsNullOrWhiteSpace(reqLine.Note) ? null : reqLine.Note.Trim(),
                    WarrantyMonths = Math.Clamp(reqLine.WarrantyMonths, 0, 120),
                    WarrantyAnchorType = NormalizeWarrantyAnchor(reqLine.WarrantyAnchorType),
                });
            }
            else
            {
                var material = ResolveMaterialFromPlanLine(planLine, byName, byCode);
                order.Items.Add(new PurchaseOrderItem
                {
                    PoCode = order.Code,
                    PlanLineId = planLine.Id,
                    MaterialCode = material.MaterialCode,
                    Sku = material.MaterialCode,
                    Name = planLine.ProductName,
                    Spec = planLine.Spec,
                    Unit = planLine.Unit,
                    KgPerUnit = reqLine.KgPerUnit is > 0m ? reqLine.KgPerUnit : PurchasingMapper.ResolvePlanLineKgPerUnit(planLine),
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    VatPercent = Math.Round(reqLine.VatPercent, 2, MidpointRounding.AwayFromZero),
                    EstPrice = ResolvePlanLineEstPrice(planLine),
                    ExpectedDeliveryDate = reqLine.ExpectedDeliveryDate,
                    Note = string.IsNullOrWhiteSpace(reqLine.Note) ? null : reqLine.Note.Trim(),
                    WarrantyMonths = Math.Clamp(reqLine.WarrantyMonths, 0, 120),
                    WarrantyAnchorType = NormalizeWarrantyAnchor(reqLine.WarrantyAnchorType),
                });
            }
        }

        if (replaceInstallments)
        {
            db.PurchaseOrderInstallments.RemoveRange(order.Installments);
            order.Installments.Clear();
            foreach (var spec in installmentSpecs)
            {
                order.Installments.Add(new PurchaseOrderInstallment
                {
                    PoCode = order.Code,
                    StageNumber = spec.StageNumber,
                    Percent = spec.Percent,
                    Status = spec.StageNumber == 1
                        ? PurchaseOrderInstallmentStatuses.Open
                        : PurchaseOrderInstallmentStatuses.Locked,
                    RequiredDocTypes = JsonSerializer.Serialize(spec.RequiredDocTypes),
                });
            }
        }

        if (string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
        {
            order.ApprovalStatus = PurchaseOrderApprovalStatuses.Draft;
            order.RejectedById = null;
            order.RejectedByName = null;
            order.RejectedAt = null;
            order.RejectReason = null;
        }

        order.TotalAmount = Math.Round(order.Items.Sum(i => PurchasingMapper.ComputePoLineAmount(i.Ordered, i.PoPrice, i.KgPerUnit)), 2);
        order.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoUpdated,
            $"Cập nhật đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> SubmitAsync(string code, CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(code, ct)) return null;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        var canSubmit =
            string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Draft, StringComparison.OrdinalIgnoreCase)
            || string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Rejected, StringComparison.OrdinalIgnoreCase);
        if (!canSubmit)
            throw new PurchasingConflictException("Chỉ gửi duyệt được PO ở trạng thái nháp hoặc bị từ chối.");

        if (order.Items.Count == 0)
            throw new PurchasingConflictException("PO chưa có dòng vật tư, không thể gửi duyệt.");

        // If resubmitting a rejected PO (which released its quota while rejected), verify remaining quota.
        if (string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
        {
            var lineIds = order.Items
                .Where(i => i.PlanLineId.HasValue)
                .Select(i => i.PlanLineId!.Value)
                .Distinct()
                .ToList();

            if (lineIds.Count > 0)
            {
                var planLines = await db.PurchasePlanLines.AsNoTracking()
                    .Where(l => lineIds.Contains(l.Id))
                    .ToDictionaryAsync(l => l.Id, ct);

                var pendingByLineId = await db.PurchaseOrderItems.AsNoTracking()
                    .Where(i => i.PlanLineId.HasValue && lineIds.Contains(i.PlanLineId.Value))
                    .Where(i => i.PoCode != order.Code)
                    .Where(i => i.PurchaseOrder.OrderPlacementStatus != PurchaseOrderPlacementStatuses.Placed
                                && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled
                                && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Rejected)
                    .GroupBy(i => i.PlanLineId!.Value)
                    .Select(g => new { LineId = g.Key, Qty = g.Sum(x => x.Ordered) })
                    .ToDictionaryAsync(x => x.LineId, x => x.Qty, ct);

                foreach (var item in order.Items)
                {
                    if (item.PlanLineId is int lineId && planLines.TryGetValue(lineId, out var planLine))
                    {
                        var pending = pendingByLineId.GetValueOrDefault(lineId, 0m);
                        var remaining = Math.Max(0m, planLine.RemainingOrderableQty - pending);
                        if (item.Ordered > remaining)
                            throw new PurchasingConflictException(
                                $"Số lượng dòng {planLine.LineNo} vượt phần còn lại ({remaining}).");
                    }
                }
            }
        }

        var now = DateTime.UtcNow;
        order.ApprovalStatus = PurchaseOrderApprovalStatuses.PendingL1;
        order.SubmittedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        order.SubmittedByName = CurrentActorName();
        order.SubmittedAt = now;
        order.L1ApprovedById = null;
        order.L1ApprovedByName = null;
        order.L1ApprovedAt = null;
        order.L2ApprovedById = null;
        order.L2ApprovedByName = null;
        order.L2ApprovedAt = null;
        order.ApprovedById = null;
        order.ApprovedByName = null;
        order.ApprovedAt = null;
        order.RejectedById = null;
        order.RejectedByName = null;
        order.RejectedAt = null;
        order.RejectReason = null;
        order.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoSubmitted,
            $"Gửi duyệt đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> ApproveL1Async(string code, CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(code, ct)) return null;

        var order = await db.PurchaseOrders.FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        if (!string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.PendingL1, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("PO không đang chờ duyệt cấp 1.");

        var now = DateTime.UtcNow;
        order.ApprovalStatus = PurchaseOrderApprovalStatuses.PendingL2;
        order.L1ApprovedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        order.L1ApprovedByName = CurrentActorName();
        order.L1ApprovedAt = now;
        order.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoApprovedL1,
            $"Duyệt cấp 1 (Trưởng cung ứng) đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> ApproveL2Async(string code, CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(code, ct)) return null;

        var order = await db.PurchaseOrders.FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        if (!string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.PendingL2, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("PO không đang chờ duyệt cấp 2.");

        var now = DateTime.UtcNow;
        var actorId = currentUser.IsAuthenticated ? currentUser.Id : (Guid?)null;
        var actorName = CurrentActorName();

        order.ApprovalStatus = PurchaseOrderApprovalStatuses.Approved;
        order.L2ApprovedById = actorId;
        order.L2ApprovedByName = actorName;
        order.L2ApprovedAt = now;
        // Sync legacy Approved* fields for backward compatibility across reports/exports.
        order.ApprovedById = actorId;
        order.ApprovedByName = actorName;
        order.ApprovedAt = now;
        order.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoApprovedL2,
            $"Duyệt cấp 2 (Hoàn tất) đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> RejectAsync(string code, string? reason, CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(code, ct)) return null;

        var order = await db.PurchaseOrders.FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        var isPending =
            string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.PendingL1, StringComparison.OrdinalIgnoreCase)
            || string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.PendingL2, StringComparison.OrdinalIgnoreCase);
        if (!isPending)
            throw new PurchasingConflictException("Chỉ từ chối được PO đang chờ duyệt cấp 1 hoặc cấp 2.");

        var now = DateTime.UtcNow;
        order.ApprovalStatus = PurchaseOrderApprovalStatuses.Rejected;
        order.RejectedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        order.RejectedByName = CurrentActorName();
        order.RejectedAt = now;
        order.RejectReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        order.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoRejected,
            $"Từ chối duyệt đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> ApproveAsync(string code, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrderPlanAsync(code, ct)) return null;
        var order = await db.PurchaseOrders.FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        if (string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Không thể duyệt PO đã hủy.");

        if (string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            return await GetByCodeAsync(code, ct);

        order.ApprovalStatus = PurchaseOrderApprovalStatuses.Approved;
        order.ApprovedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        order.ApprovedByName = currentUser.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(currentUser.Name) ? currentUser.Email : currentUser.Name)
            : null;
        order.ApprovedAt = DateTime.UtcNow;
        order.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoApproved,
            $"Duyệt đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> UnapproveAsync(string code, CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await LockOrderPlanAsync(code, ct)) return null;
        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        if (string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Không thể bỏ duyệt PO đã hủy.");

        if (order.Items.Any(i => i.Received > 0 || i.AcceptedServiceQty > 0))
            throw new PurchasingConflictException("Không thể bỏ duyệt PO đã có số lượng nhận hoặc nghiệm thu.");

        var isPlaced = string.Equals(order.OrderPlacementStatus, PurchaseOrderPlacementStatuses.Placed, StringComparison.OrdinalIgnoreCase);
        if (isPlaced)
        {
            if (!AdminRoleCheck.IsAdmin(currentUser, null))
                throw new PurchasingConflictException("Không thể bỏ duyệt PO đã đặt hàng.");

            var hasActiveWarehouseTx = await db.WarehouseTransactions.AsNoTracking()
                .AnyAsync(t => t.ReferenceCode == code && t.ApprovalStatus != ApprovalStatus.Rejected, ct);
            if (hasActiveWarehouseTx)
                throw new PurchasingConflictException("Không thể hủy duyệt PO đã phát sinh phiếu kho chưa từ chối.");

            var hasActivePayment = await db.PurchasePayments.AsNoTracking()
                .AnyAsync(p => p.PoCode == code && p.Status != PurchasePaymentStatuses.Cancelled, ct);
            if (hasActivePayment)
                throw new PurchasingConflictException("Không thể hủy duyệt PO đã có đề nghị thanh toán chưa hủy.");

            var hasActiveDefect = await db.PurchaseDefects.AsNoTracking()
                .AnyAsync(d => d.PoCode == code && d.Status != PurchaseDefectStatuses.Rejected, ct);
            if (hasActiveDefect)
                throw new PurchasingConflictException("Không thể hủy duyệt PO đã phát sinh phiếu hàng lỗi chưa từ chối.");

            var planLineIds = order.Items
                .Where(i => i.PlanLineId.HasValue)
                .Select(i => i.PlanLineId!.Value)
                .Distinct()
                .ToList();

            var planLines = planLineIds.Count == 0
                ? new Dictionary<int, PurchasePlanLine>()
                : await db.PurchasePlanLines
                    .Where(l => planLineIds.Contains(l.Id))
                    .ToDictionaryAsync(l => l.Id, ct);

            foreach (var item in order.Items)
            {
                if (item.PlanLineId is int lineId && planLines.TryGetValue(lineId, out var planLine))
                {
                    planLine.OrderedQty = Math.Max(0m, planLine.OrderedQty - item.Ordered);
                    planLine.PurchaseStatus = ResolvePurchaseStatus(planLine);
                }
            }

            await RecalculatePlanLinePurchasePricingAsync(
                planLineIds, planLines, excludePoCode: order.Code, includeItems: null, ct);

            await PurchasePlanService.SyncOpenRevisionLinesAsync(db, planLines.Values, ct);

            var plan = await RequirePlanAsync(order.PlanCode, ct);
            planService.RecalcTotals(plan);

            order.OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced;
            order.PlacedById = null;
            order.PlacedByName = null;
            order.PlacedAt = null;
        }

        order.ApprovalStatus = PurchaseOrderApprovalStatuses.Draft;
        order.SubmittedById = null;
        order.SubmittedByName = null;
        order.SubmittedAt = null;
        order.L1ApprovedById = null;
        order.L1ApprovedByName = null;
        order.L1ApprovedAt = null;
        order.L2ApprovedById = null;
        order.L2ApprovedByName = null;
        order.L2ApprovedAt = null;
        order.RejectedById = null;
        order.RejectedByName = null;
        order.RejectedAt = null;
        order.RejectReason = null;
        order.ApprovedById = null;
        order.ApprovedByName = null;
        order.ApprovedAt = null;
        order.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoUnapproved,
            $"Hủy duyệt đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> PlaceAsync(string code, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrderPlanAsync(code, ct)) return null;
        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        if (!string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ đặt hàng được PO đã duyệt.");

        if (string.Equals(order.OrderPlacementStatus, PurchaseOrderPlacementStatuses.Placed, StringComparison.OrdinalIgnoreCase))
            return await GetByCodeAsync(code, ct);

        var planLineIds = order.Items
            .Where(i => i.PlanLineId.HasValue)
            .Select(i => i.PlanLineId!.Value)
            .Distinct()
            .ToList();

        var planLines = await db.PurchasePlanLines
            .Where(l => planLineIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, ct);

        foreach (var item in order.Items)
        {
            if (item.PlanLineId is not int lineId || !planLines.TryGetValue(lineId, out var planLine))
                throw new PurchasingConflictException("PO có dòng không gắn KHMH.");

            if (item.Ordered > planLine.RemainingOrderableQty)
                throw new PurchasingConflictException(
                    $"Dòng {planLine.LineNo}: số lượng vượt phần còn lại ({planLine.RemainingOrderableQty}).");

            planLine.OrderedQty += item.Ordered;
            planLine.OrderedDate ??= order.OrderDate;
            planLine.PurchaseStatus = ResolvePurchaseStatus(planLine);
            if (string.IsNullOrWhiteSpace(planLine.PurchaseSupplierName))
                planLine.PurchaseSupplierName = order.SupplierNameSnapshot;
        }

        await RecalculatePlanLinePurchasePricingAsync(
            planLineIds, planLines, excludePoCode: order.Code, includeItems: order.Items, ct);

        await PurchasePlanService.SyncOpenRevisionLinesAsync(db, planLines.Values, ct);

        // Backfill MaterialCode nếu lúc tạo PO chưa khớp VT (không xóa Name/Sku hiện có).
        var materials = await db.Materials.AsNoTracking().Where(m => m.IsActive).ToListAsync(ct);
        var (byName, byCode) = BuildMaterialLookups(materials);
        foreach (var item in order.Items)
        {
            if (!string.IsNullOrWhiteSpace(item.MaterialCode))
                continue;
            if (item.PlanLineId.HasValue && planLines.TryGetValue(item.PlanLineId.Value, out var pl)
                && pl.LineType is PurchasePlanLineTypes.Service or PurchasePlanLineTypes.Expense)
                continue;
            var material = ResolveMaterial(item.Name, byName, byCode);
            if (material is null)
                continue;
            item.MaterialCode = material.MaterialCode;
            if (string.IsNullOrWhiteSpace(item.Sku))
                item.Sku = material.MaterialCode;
        }

        var plan = await RequirePlanAsync(order.PlanCode, ct);
        planService.RecalcTotals(plan);

        order.OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed;
        order.PlacedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        order.PlacedByName = currentUser.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(currentUser.Name) ? currentUser.Email : currentUser.Name)
            : null;
        order.PlacedAt = DateTime.UtcNow;
        order.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoPlaced,
            $"Đặt hàng NCC đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> CancelAsync(
        string code, string? reason, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrderPlanAsync(code, ct)) return null;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .Include(o => o.Plan)
                .ThenInclude(p => p!.Lines)
            .FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        if (string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("PO đã hủy trước đó.");

        if (!string.Equals(order.DeliveryStatus, PurchaseOrderDeliveryStatuses.None, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Không thể hủy PO đã phát sinh giao nhận hàng.");

        if (!string.Equals(order.PaymentStatus, PurchaseOrderPaymentStatuses.Unpaid, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Không thể hủy PO đã phát sinh thanh toán.");

        var hasActivePayment = await db.PurchasePayments.AsNoTracking()
            .AnyAsync(p => p.PoCode == order.Code && p.Status != PurchasePaymentStatuses.Cancelled, ct);
        if (hasActivePayment)
            throw new PurchasingConflictException("Không thể hủy PO đang có đề nghị thanh toán chưa hủy.");

        var warehouseTxs = await db.WarehouseTransactions
            .Include(t => t.Items)
            .Where(t => t.ReferenceCode == order.Code)
            .ToListAsync(ct);

        var linkedTicketCodes = warehouseTxs
            .Where(t => t.TransactionType == TransactionType.Import && !string.IsNullOrWhiteSpace(t.LinkedTicketCode))
            .Select(t => t.LinkedTicketCode!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (linkedTicketCodes.Count > 0)
        {
            var existingCodes = warehouseTxs
                .Select(t => t.TicketCode)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var extraLinkedTxs = await db.WarehouseTransactions
                .Include(t => t.Items)
                .Where(t => linkedTicketCodes.Contains(t.TicketCode))
                .ToListAsync(ct);

            foreach (var extra in extraLinkedTxs)
            {
                if (existingCodes.Add(extra.TicketCode))
                    warehouseTxs.Add(extra);
            }
        }

        if (warehouseTxs.Any(t =>
                t.ApprovalStatus == ApprovalStatus.Approved
                || t.WarehouseApprovalStatus == WarehouseKeeperApprovalStatus.Approved))
        {
            throw new PurchasingConflictException("Không thể hủy PO đã có phiếu kho được duyệt.");
        }

        var hasActiveDefect = await db.PurchaseDefects.AsNoTracking()
            .AnyAsync(d => d.PoCode == order.Code && d.Status != PurchaseDefectStatuses.Rejected, ct);
        if (hasActiveDefect)
            throw new PurchasingConflictException("Không thể hủy PO đã phát sinh phiếu hàng lỗi chưa từ chối.");

        var removedTickets = await CancelOrderDraftWarehouseTransactionsAsync(db, Inventory, [order.Code], ct);

        if (string.Equals(order.OrderPlacementStatus, PurchaseOrderPlacementStatuses.Placed, StringComparison.OrdinalIgnoreCase))
        {
            var planLineIds = order.Items
                .Where(i => i.PlanLineId.HasValue)
                .Select(i => i.PlanLineId!.Value)
                .Distinct()
                .ToList();

            var planLines = await db.PurchasePlanLines
                .Where(l => planLineIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, ct);

            foreach (var item in order.Items)
            {
                if (item.PlanLineId is int lineId && planLines.TryGetValue(lineId, out var planLine))
                {
                    planLine.OrderedQty = Math.Max(0m, planLine.OrderedQty - item.Ordered);
                    planLine.PurchaseStatus = ResolvePurchaseStatus(planLine);
                }
            }

            await RecalculatePlanLinePurchasePricingAsync(
                planLineIds, planLines, excludePoCode: order.Code, includeItems: null, ct);

            await PurchasePlanService.SyncOpenRevisionLinesAsync(db, planLines.Values, ct);

            if (order.Plan is not null)
                planService.RecalcTotals(order.Plan);
        }

        order.ApprovalStatus = PurchaseOrderApprovalStatuses.Cancelled;
        order.OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            var cancelNote = $"[Hủy PO] {reason.Trim()}";
            order.Note = string.IsNullOrWhiteSpace(order.Note)
                ? cancelNote
                : $"{order.Note}\n{cancelNote}";
        }
        order.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        if (!AdminRoleCheck.IsAdmin(currentUser, null))
        {
            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Purchasing,
                ActivityActions.PoCancelled,
                $"Hủy đơn đặt hàng [{code}]",
                ActivityCategories.Order,
                EntityType: "purchase_order",
                EntityCode: code), ct);

            foreach (var ticketCode in removedTickets)
            {
                var isExport = ticketCode.StartsWith("XK-", StringComparison.OrdinalIgnoreCase);
                await activity.WriteAsync(new ActivityEventWriteRequest(
                    ActivityModules.Wms,
                    isExport ? ActivityActions.ExportDeleted : ActivityActions.ImportDeleted,
                    $"Phiếu [{ticketCode}] bị hủy do hủy PO [{code}]",
                    isExport ? ActivityCategories.Export : ActivityCategories.Import,
                    EntityType: isExport ? "warehouse_export" : "warehouse_import",
                    EntityCode: ticketCode), ct);
            }
        }

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchaseOrderDetailDto?> AcceptServicesAsync(
        string code, AcceptServicesRequest request, CancellationToken ct = default)
    {
        if (request.Items is null || request.Items.Count == 0)
            throw new PurchasingConflictException("Cần chọn ít nhất một dòng dịch vụ/chi phí để nghiệm thu.");

        if (request.Items.GroupBy(i => i.PoItemId).Any(g => g.Count() > 1))
            throw new PurchasingConflictException("Mỗi dòng PO chỉ được xuất hiện một lần trong yêu cầu nghiệm thu.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrderPlanAsync(code, ct)) return null;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
                .ThenInclude(i => i.PlanLine)
            .FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null) return null;

        if (!string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Approved, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(order.OrderPlacementStatus, PurchaseOrderPlacementStatuses.Placed, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ nghiệm thu dịch vụ/chi phí trên PO đã duyệt và đã đặt hàng.");

        var itemsById = order.Items.ToDictionary(i => i.Id);
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        var actorName = currentUser.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(currentUser.Name) ? currentUser.Email : currentUser.Name)
            : null;
        var now = DateTime.UtcNow;

        foreach (var reqItem in request.Items)
        {
            if (!itemsById.TryGetValue(reqItem.PoItemId, out var poItem))
                throw new PurchasingConflictException($"Không tìm thấy dòng PO #{reqItem.PoItemId} trên đơn {code}.");

            if (poItem.PlanLine?.LineType is not (PurchasePlanLineTypes.Service or PurchasePlanLineTypes.Expense))
                throw new PurchasingConflictException(
                    $"Dòng '{poItem.Name}' không phải dịch vụ hoặc chi phí ngoài, không thể nghiệm thu.");

            if (reqItem.AcceptedQty < 0 || reqItem.AcceptedQty > poItem.Ordered)
                throw new PurchasingConflictException(
                    $"Số lượng nghiệm thu cho '{poItem.Name}' phải từ 0 đến {poItem.Ordered:0.##}.");

            var prevAccepted = poItem.AcceptedServiceQty;
            poItem.AcceptedServiceQty = reqItem.AcceptedQty;
            poItem.ServiceAcceptanceNote = note;
            poItem.ServiceAcceptedAt = now;
            poItem.ServiceAcceptedByName = actorName;

            if (poItem.PlanLine is not null)
            {
                poItem.PlanLine.ReceivedQty = Math.Max(0m, poItem.PlanLine.ReceivedQty + (reqItem.AcceptedQty - prevAccepted));
                if (reqItem.AcceptedQty > 0)
                    poItem.PlanLine.ActualReceiptDate ??= VietnamClock.Today;
                poItem.PlanLine.PurchaseStatus = ResolvePurchaseStatus(poItem.PlanLine);
            }
        }

        var updatedPlanLines = order.Items
            .Where(i => i.PlanLine is not null)
            .Select(i => i.PlanLine!)
            .Distinct()
            .ToList();
        await PurchasePlanService.SyncOpenRevisionLinesAsync(db, updatedPlanLines, ct);

        order.DeliveryStatus = PurchaseOrderReceiptService.ResolveDeliveryStatus(order.Items);
        order.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoUpdated,
            $"Nghiệm thu dịch vụ/chi phí đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    private static decimal ResolvePlanLineEstPrice(PurchasePlanLine planLine) =>
        planLine.PurchaseUnitPrice
        ?? planLine.SelectedUnitPrice
        ?? planLine.ProposalUnitPrice
        ?? planLine.BudgetUnitPrice
        ?? 0m;

    private string? CurrentActorName() =>
        currentUser.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(currentUser.Name) ? currentUser.Email : currentUser.Name)
            : null;

    /// <summary>
    /// Recalculates PurchaseAmount (sum of Ordered * PoPrice) across all non-cancelled Placed POs
    /// referencing each affected KHMH plan line.
    /// Preserves existing PurchaseUnitPrice (imported from KHMH Excel MUA HÀNG column) so placing,
    /// cancelling, or unapproving a PO never overwrites or clears the baseline plan unit price;
    /// only backfills PurchaseUnitPrice when it was null.
    /// Never modifies ProposalUnitPrice or SelectedUnitPrice.
    /// </summary>
    private async Task RecalculatePlanLinePurchasePricingAsync(
        IReadOnlyCollection<int> planLineIds,
        IDictionary<int, PurchasePlanLine> planLines,
        string? excludePoCode,
        IEnumerable<PurchaseOrderItem>? includeItems,
        CancellationToken ct)
    {
        if (planLineIds.Count == 0) return;

        var existingPlacedItems = await db.PurchaseOrderItems.AsNoTracking()
            .Where(i => i.PlanLineId.HasValue && planLineIds.Contains(i.PlanLineId.Value))
            .Where(i => i.PurchaseOrder.OrderPlacementStatus == PurchaseOrderPlacementStatuses.Placed
                        && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled)
            .Where(i => excludePoCode == null || i.PoCode != excludePoCode)
            .Select(i => new { LineId = i.PlanLineId!.Value, i.Ordered, i.PoPrice, i.KgPerUnit })
            .ToListAsync(ct);

        var totalsByLine = new Dictionary<int, (decimal Qty, decimal WeightQty, decimal Amount)>();
        foreach (var row in existingPlacedItems)
        {
            totalsByLine.TryGetValue(row.LineId, out var acc);
            var lineAmount = PurchasingMapper.ComputePoLineAmount(row.Ordered, row.PoPrice, row.KgPerUnit);
            var weightQty = row.Ordered * (row.KgPerUnit is > 0m ? row.KgPerUnit.Value : 1m);
            totalsByLine[row.LineId] = (acc.Qty + row.Ordered, acc.WeightQty + weightQty, acc.Amount + lineAmount);
        }

        if (includeItems is not null)
        {
            foreach (var item in includeItems)
            {
                if (item.PlanLineId is not int lineId || !planLines.ContainsKey(lineId))
                    continue;
                totalsByLine.TryGetValue(lineId, out var acc);
                var lineAmount = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
                var weightQty = item.Ordered * (item.KgPerUnit is > 0m ? item.KgPerUnit.Value : 1m);
                totalsByLine[lineId] = (acc.Qty + item.Ordered, acc.WeightQty + weightQty, acc.Amount + lineAmount);
            }
        }

        foreach (var lineId in planLineIds)
        {
            if (!planLines.TryGetValue(lineId, out var planLine))
                continue;

            if (totalsByLine.TryGetValue(lineId, out var total) && total.Qty > 0m)
            {
                planLine.PurchaseAmount = Math.Round(total.Amount, 2);
                var divisor = total.WeightQty > 0m ? total.WeightQty : total.Qty;
                planLine.PurchaseUnitPrice ??= Math.Round(total.Amount / divisor, 10);
            }
            else
            {
                planLine.PurchaseAmount = null;
            }
        }
    }

    private static void EnsureUniquePlanLines(IEnumerable<CreatePurchaseOrderLineRequest> lines)
    {
        if (lines.GroupBy(line => line.PlanLineId).Any(group => group.Count() > 1))
            throw new PurchasingConflictException("Mỗi dòng KHMH chỉ được xuất hiện một lần trong PO.");
    }

    private async Task<bool> LockOrderPlanAsync(string code, CancellationToken ct)
    {
        // Read only the immutable plan key before the lock. Load mutable state afterwards.
        var planCode = await db.PurchaseOrders.AsNoTracking()
            .Where(order => order.Code == code)
            .Select(order => order.PlanCode)
            .FirstOrDefaultAsync(ct);
        if (planCode is null) return false;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{planCode}", ct);
        return true;
    }

    internal static async Task<List<string>> CancelOrderDraftWarehouseTransactionsAsync(
        WarehouseDbContext db,
        IInventoryDomainService inventory,
        IReadOnlyCollection<string> poCodes,
        CancellationToken ct = default)
    {
        if (poCodes.Count == 0)
            return [];

        var draftTxs = await db.WarehouseTransactions
            .Include(t => t.Items)
            .Where(t => t.ReferenceCode != null
                && poCodes.Contains(t.ReferenceCode)
                && (t.ApprovalStatus == ApprovalStatus.Draft || t.ApprovalStatus == ApprovalStatus.Pending))
            .ToListAsync(ct);

        var linkedTicketCodes = draftTxs
            .Where(t => t.TransactionType == TransactionType.Import && !string.IsNullOrWhiteSpace(t.LinkedTicketCode))
            .Select(t => t.LinkedTicketCode!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (linkedTicketCodes.Count > 0)
        {
            var existingCodes = draftTxs
                .Select(t => t.TicketCode)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var extraLinkedTxs = await db.WarehouseTransactions
                .Include(t => t.Items)
                .Where(t => linkedTicketCodes.Contains(t.TicketCode)
                    && (t.ApprovalStatus == ApprovalStatus.Draft || t.ApprovalStatus == ApprovalStatus.Pending))
                .ToListAsync(ct);

            foreach (var extra in extraLinkedTxs)
            {
                if (existingCodes.Add(extra.TicketCode))
                    draftTxs.Add(extra);
            }
        }

        var removedTickets = new List<string>(draftTxs.Count);
        foreach (var wtx in draftTxs)
        {
            if (wtx.TransactionType == TransactionType.Import)
            {
                await inventory.CancelReservationsAsync(wtx.TicketCode, ct);
                await inventory.CancelProjectImportPlannedAsync(wtx, ct);
            }
            else if (wtx.TransactionType == TransactionType.Export)
            {
                await inventory.CancelProjectExportPlannedAsync(wtx, ct);
            }

            db.WarehouseTransactions.Remove(wtx);
            removedTickets.Add(wtx.TicketCode);
        }

        return removedTickets;
    }

    public static async Task<int> CleanupOrphanedDraftsForCancelledPosAsync(
        WarehouseDbContext db,
        IInventoryDomainService inventory,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        var cancelledPoCodesWithOrphans = await db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => t.ReferenceCode != null
                && (t.ApprovalStatus == ApprovalStatus.Draft || t.ApprovalStatus == ApprovalStatus.Pending)
                && db.PurchaseOrders.Any(o =>
                    o.Code == t.ReferenceCode
                    && o.ApprovalStatus == PurchaseOrderApprovalStatuses.Cancelled))
            .Select(t => t.ReferenceCode!)
            .Distinct()
            .ToListAsync(ct);

        if (cancelledPoCodesWithOrphans.Count == 0)
            return 0;

        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        var removed = await CancelOrderDraftWarehouseTransactionsAsync(
            db, inventory, cancelledPoCodesWithOrphans, ct);

        if (removed.Count == 0)
            return 0;

        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);

        logger?.LogInformation(
            "Cleaned up {Count} orphaned draft warehouse vouchers for cancelled POs: {Tickets}",
            removed.Count,
            string.Join(", ", removed));

        return removed.Count;
    }
}
