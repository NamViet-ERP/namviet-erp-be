using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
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
                        && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled)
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
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    EstPrice = planLine.BudgetUnitPrice ?? planLine.ProposalUnitPrice ?? 0,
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
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    EstPrice = planLine.BudgetUnitPrice ?? planLine.ProposalUnitPrice ?? 0,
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

        order.TotalAmount = Math.Round(order.Items.Sum(i => i.Ordered * i.PoPrice), 2);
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

        if (!string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Draft, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ sửa được PO ở trạng thái draft.");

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
                        && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled)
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
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    EstPrice = planLine.BudgetUnitPrice ?? planLine.ProposalUnitPrice ?? 0,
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
                    Ordered = reqLine.Qty,
                    Received = 0,
                    PoPrice = reqLine.UnitPrice,
                    EstPrice = planLine.BudgetUnitPrice ?? planLine.ProposalUnitPrice ?? 0,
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

        order.TotalAmount = Math.Round(order.Items.Sum(i => i.Ordered * i.PoPrice), 2);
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

            var plan = await RequirePlanAsync(order.PlanCode, ct);
            planService.RecalcTotals(plan);

            order.OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced;
            order.PlacedById = null;
            order.PlacedByName = null;
            order.PlacedAt = null;
        }

        order.ApprovalStatus = PurchaseOrderApprovalStatuses.Draft;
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
            if (planLine.PurchaseUnitPrice is null)
                planLine.PurchaseUnitPrice = item.PoPrice;
            if (planLine.PurchaseAmount is null)
                planLine.PurchaseAmount = Math.Round(item.Ordered * item.PoPrice, 2);
        }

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

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PoCancelled,
            $"Hủy đơn đặt hàng [{code}]",
            ActivityCategories.Order,
            EntityType: "purchase_order",
            EntityCode: code), ct);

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
}
