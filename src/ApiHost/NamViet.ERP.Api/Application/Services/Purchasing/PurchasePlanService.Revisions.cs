using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.SupplierEvaluation;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public sealed partial class PurchasePlanService
{
    private static readonly JsonSerializerOptions PlanRevisionJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<PurchasePlanRevisionDto>?> ListRevisionsAsync(
        string code, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        var plan = await db.PurchasePlans.AsNoTracking()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is null) return null;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.view", "purchasing.factory.view");

        var rows = await db.PurchasePlanRevisions.AsNoTracking()
            .Where(r => r.PlanCode == trimmed)
            .OrderByDescending(r => r.RevisionNumber)
            .ToListAsync(ct);

        var liveById = plan.Lines.ToDictionary(l => l.Id);
        var approvedByNumber = rows
            .Where(r => string.Equals(r.Status, PurchasePlanRevisionStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.RevisionNumber)
            .ToList();

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);

        return rows.Select(r =>
        {
            var prevApproved = approvedByNumber
                .Where(a => a.RevisionNumber < r.RevisionNumber)
                .LastOrDefault();
            var baselineLines = prevApproved is not null
                ? DeserializePlanRevisionLines(prevApproved.LinesJson)
                : (r.RevisionNumber == 1 ? DeserializePlanRevisionLines(r.LinesJson) : BuildPlanBaselineLines(plan.Lines));
            return ToPlanRevisionDto(r, baselineLines, liveById, sortPlan);
        }).ToList();
    }

    public async Task<PurchasePlanRevisionDto?> CreateRevisionAsync(
        string code, CreatePurchasePlanRevisionRequest? request, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{trimmed}", ct);

        var plan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is null) return null;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.update", "purchasing.factory.update");

        EnsurePlanAllowsInPlaceRevision(plan);

        var existingRevisions = await db.PurchasePlanRevisions
            .Where(r => r.PlanCode == plan.Code)
            .ToListAsync(ct);

        var hasOpen = existingRevisions.Any(r =>
            r.Status is PurchasePlanRevisionStatuses.Draft
                or PurchasePlanRevisionStatuses.PendingL1
                or PurchasePlanRevisionStatuses.PendingL2);
        if (hasOpen)
            throw new PurchasingConflictException(
                "Kế hoạch đang có một phiên bản điều chỉnh chưa hoàn tất (nháp hoặc chờ duyệt). Vui lòng xử lý hoặc xóa trước khi tạo mới.");

        var now = DateTime.UtcNow;
        var actorId = CreatedByResolver.ResolveId(currentUser);
        var actorName = CreatedByResolver.Resolve(currentUser);
        var baselineLines = BuildPlanBaselineLines(plan.Lines);
        var baselineJson = JsonSerializer.Serialize(baselineLines, PlanRevisionJsonOptions);

        int maxRev;
        if (existingRevisions.Count == 0)
        {
            var v1 = new PurchasePlanRevision
            {
                PlanCode = plan.Code,
                RevisionNumber = 1,
                Status = PurchasePlanRevisionStatuses.Approved,
                Reason = "Phiên bản gốc (baseline)",
                Note = plan.Note,
                BudgetTotal = plan.BudgetTotal,
                PreviousBudgetTotal = plan.BudgetTotal,
                LinesJson = baselineJson,
                CreatedById = plan.CreatedById ?? actorId,
                CreatedByName = plan.CreatedByName ?? actorName,
                CreatedAt = plan.L2ApprovedAt ?? plan.CreatedAt,
                SubmittedAt = plan.SubmittedAt,
                L1ApprovedById = plan.L1ApprovedById,
                L1ApprovedByName = plan.L1ApprovedByName,
                L1ApprovedAt = plan.L1ApprovedAt,
                L2ApprovedById = plan.L2ApprovedById,
                L2ApprovedByName = plan.L2ApprovedByName,
                L2ApprovedAt = plan.L2ApprovedAt,
                UpdatedAt = now,
            };
            db.PurchasePlanRevisions.Add(v1);
            maxRev = 1;
        }
        else
        {
            maxRev = existingRevisions.Max(r => r.RevisionNumber);
        }

        var nextRevNumber = maxRev + 1;
        var draft = new PurchasePlanRevision
        {
            PlanCode = plan.Code,
            RevisionNumber = nextRevNumber,
            Status = PurchasePlanRevisionStatuses.Draft,
            Reason = ClampLength(request?.Reason, 2000),
            Note = ClampLength(plan.Note, 2000),
            BudgetTotal = plan.BudgetTotal,
            PreviousBudgetTotal = plan.BudgetTotal,
            LinesJson = baselineJson,
            CreatedById = actorId,
            CreatedByName = actorName,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.PurchasePlanRevisions.Add(draft);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Tạo bản điều chỉnh v{nextRevNumber} cho [{plan.Code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: plan.Code), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToPlanRevisionDto(draft, baselineLines, plan.Lines.ToDictionary(l => l.Id), sortPlan);
    }

    public async Task<PurchasePlanRevisionDto?> UpdateRevisionAsync(
        string code, int revisionId, UpdatePurchasePlanRevisionRequest request, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{trimmed}", ct);

        var plan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is null) return null;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.update", "purchasing.factory.update");

        var revision = await db.PurchasePlanRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PlanCode == plan.Code, ct);
        if (revision is null) return null;

        var isEditable = revision.Status is PurchasePlanRevisionStatuses.Draft
            or PurchasePlanRevisionStatuses.Rejected;
        if (!isEditable)
            throw new PurchasingConflictException("Chỉ sửa được bản điều chỉnh ở trạng thái nháp hoặc bị từ chối.");

        if (request.Lines is null || request.Lines.Count == 0)
            throw new PurchasingConflictException("Bản điều chỉnh phải có ít nhất một dòng.");

        var validatedLines = await ValidateAndBuildPlanRevisionLinesAsync(plan, request.Lines, ct);
        var newBudgetTotal = Math.Round(validatedLines.Sum(l => l.BudgetAmount ?? 0m), 2);

        revision.Reason = ClampLength(request.Reason, 2000);
        revision.Note = request.Note is null ? ClampLength(revision.Note, 2000) : ClampLength(request.Note, 2000);
        revision.PreviousBudgetTotal = plan.BudgetTotal;
        revision.BudgetTotal = newBudgetTotal;
        revision.LinesJson = JsonSerializer.Serialize(validatedLines, PlanRevisionJsonOptions);

        if (string.Equals(revision.Status, PurchasePlanRevisionStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
        {
            revision.Status = PurchasePlanRevisionStatuses.Draft;
            revision.RejectedById = null;
            revision.RejectedByName = null;
            revision.RejectedAt = null;
            revision.RejectReason = null;
        }

        revision.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        var baselineLines = BuildPlanBaselineLines(plan.Lines);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToPlanRevisionDto(revision, baselineLines, plan.Lines.ToDictionary(l => l.Id), sortPlan);
    }

    public async Task<PurchasePlanRevisionDto?> SubmitRevisionAsync(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{trimmed}", ct);

        var plan = await db.PurchasePlans.AsNoTracking()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is null) return null;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.submit", "purchasing.factory.update");

        var revision = await db.PurchasePlanRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PlanCode == trimmed, ct);
        if (revision is null) return null;

        var canSubmit = revision.Status is PurchasePlanRevisionStatuses.Draft
            or PurchasePlanRevisionStatuses.Rejected;
        if (!canSubmit)
            throw new PurchasingConflictException("Chỉ gửi duyệt được bản điều chỉnh ở trạng thái nháp hoặc bị từ chối.");

        if (string.IsNullOrWhiteSpace(revision.Reason))
            throw new PurchasingConflictException("Vui lòng nhập lý do điều chỉnh trước khi gửi duyệt.");

        var revLines = DeserializePlanRevisionLines(revision.LinesJson);
        if (revLines.Count == 0)
            throw new PurchasingConflictException("Bản điều chỉnh phải có ít nhất một dòng.");

        var now = DateTime.UtcNow;
        var actorId = CreatedByResolver.ResolveId(currentUser);
        var actorName = CreatedByResolver.Resolve(currentUser);

        revision.Status = PurchasePlanRevisionStatuses.PendingL1;
        revision.SubmittedById = actorId;
        revision.SubmittedByName = actorName;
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
            ActivityActions.PlanUpdated,
            $"Gửi duyệt bản điều chỉnh v{revision.RevisionNumber} cho [{trimmed}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: trimmed), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToPlanRevisionDto(revision, BuildPlanBaselineLines(plan.Lines), plan.Lines.ToDictionary(l => l.Id), sortPlan);
    }

    public async Task<PurchasePlanRevisionDto?> ApproveRevisionL1Async(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{trimmed}", ct);

        var plan = await db.PurchasePlans.AsNoTracking()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is null) return null;

        var revision = await db.PurchasePlanRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PlanCode == trimmed, ct);
        if (revision is null) return null;

        if (!string.Equals(revision.Status, PurchasePlanRevisionStatuses.PendingL1, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Bản điều chỉnh không đang chờ duyệt cấp 1.");

        var now = DateTime.UtcNow;
        revision.Status = PurchasePlanRevisionStatuses.PendingL2;
        revision.L1ApprovedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        revision.L1ApprovedByName = CurrentPlanActorName();
        revision.L1ApprovedAt = now;
        revision.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Duyệt cấp 1 bản điều chỉnh v{revision.RevisionNumber} cho [{trimmed}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: trimmed), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToPlanRevisionDto(revision, BuildPlanBaselineLines(plan.Lines), plan.Lines.ToDictionary(l => l.Id), sortPlan);
    }

    public async Task<PurchasePlanRevisionDto?> ApproveRevisionL2Async(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{trimmed}", ct);

        var plan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is null) return null;

        var revision = await db.PurchasePlanRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PlanCode == plan.Code, ct);
        if (revision is null) return null;

        if (!string.Equals(revision.Status, PurchasePlanRevisionStatuses.PendingL2, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Bản điều chỉnh không đang chờ duyệt cấp 2.");

        EnsurePlanAllowsInPlaceRevision(plan);

        var revLines = DeserializePlanRevisionLines(revision.LinesJson);
        if (revLines.Count == 0)
            throw new PurchasingConflictException("Bản điều chỉnh phải có ít nhất một dòng.");

        var baselineLines = BuildPlanBaselineLines(plan.Lines);

        // Re-validate ALL live guards against current DB state before mutating anything.
        var reqLines = revLines.Select(l => new UpdatePurchasePlanRevisionLineRequest(
            PlanLineId: l.PlanLineId,
            LineType: l.LineType,
            SystemName: l.SystemName,
            Category: l.Category,
            MaterialCode: l.MaterialCode,
            ProductName: l.ProductName,
            Spec: l.Spec,
            Description: l.Description,
            Unit: l.Unit,
            Quantity: l.Quantity,
            KgPerUnit: l.KgPerUnit,
            BudgetUnitPrice: l.BudgetUnitPrice,
            BudgetAmount: l.BudgetAmount,
            RequiredDate: l.RequiredDate,
            ExpectedDeliveryDate: l.ExpectedDeliveryDate,
            LineNote: l.LineNote,
            ProposalKgPerUnit: l.ProposalKgPerUnit,
            ProposalUnitPrice: l.ProposalUnitPrice,
            ProposalAmount: l.ProposalAmount,
            ProposalSupplierName: l.ProposalSupplierName,
            ProposalNote: l.ProposalNote,
            ProposalStatus: l.ProposalStatus,
            PurchaseKgPerUnit: l.PurchaseKgPerUnit,
            PurchaseUnitPrice: l.PurchaseUnitPrice,
            PurchaseAmount: l.PurchaseAmount,
            PurchaseSupplierName: l.PurchaseSupplierName,
            PurchaseNote: l.PurchaseNote,
            SelectedUnitPrice: l.SelectedUnitPrice,
            SelectedKgPerUnit: l.SelectedKgPerUnit,
            SelectedAmount: l.SelectedAmount,
            SelectedSupplierName: l.SelectedSupplierName,
            SelectionReason: l.SelectionReason,
            GeneralIssuedQty: l.GeneralIssuedQty,
            MaterialGroup: l.MaterialGroup)).ToList();

        var validatedLines = await ValidateAndBuildPlanRevisionLinesAsync(plan, reqLines, ct);

        var existingById = plan.Lines.ToDictionary(l => l.Id);
        var keptIds = validatedLines
            .Where(l => l.PlanLineId.HasValue)
            .Select(l => l.PlanLineId!.Value)
            .ToHashSet();

        var deletedLines = plan.Lines
            .Where(l => !keptIds.Contains(l.Id))
            .ToList();

        // Handle PO item references for deleted lines BEFORE removing them.
        if (deletedLines.Count > 0)
        {
            var deletedIds = deletedLines.Select(l => l.Id).ToList();
            var refPoItems = await db.PurchaseOrderItems
                .IgnoreQueryFilters()
                .Include(i => i.PurchaseOrder)
                    .ThenInclude(o => o.Items)
                .Where(i => i.PlanLineId.HasValue && deletedIds.Contains(i.PlanLineId.Value))
                .ToListAsync(ct);

            var touchedDraftPos = new HashSet<PurchaseOrder>();

            foreach (var poItem in refPoItems)
            {
                var po = poItem.PurchaseOrder;
                if (po is null || po.DeletedAt is not null)
                {
                    poItem.PlanLineId = null;
                    continue;
                }

                var isCancelledOrRejected =
                    string.Equals(po.ApprovalStatus, PurchaseOrderApprovalStatuses.Cancelled, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(po.ApprovalStatus, PurchaseOrderApprovalStatuses.Rejected, StringComparison.OrdinalIgnoreCase);

                if (isCancelledOrRejected)
                {
                    // CRITICAL FK DeleteBehavior.Restrict fix: sever link so PostgreSQL never throws 23503.
                    poItem.PlanLineId = null;
                    continue;
                }

                var isDraftNotPlaced =
                    string.Equals(po.ApprovalStatus, PurchaseOrderApprovalStatuses.Draft, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(po.OrderPlacementStatus, PurchaseOrderPlacementStatuses.NotPlaced, StringComparison.OrdinalIgnoreCase);

                if (isDraftNotPlaced)
                {
                    po.Items.Remove(poItem);
                    db.PurchaseOrderItems.Remove(poItem);
                    touchedDraftPos.Add(po);
                    continue;
                }

                var lineName = poItem.PlanLineId is int lid && existingById.TryGetValue(lid, out var dl)
                    ? dl.ProductName
                    : poItem.Name;
                throw new PurchasingConflictException(
                    $"Không thể xóa dòng '{lineName}' vì đang được tham chiếu bởi đơn mua hàng {po.Code} ({po.ApprovalStatus}).");
            }

            foreach (var draftPo in touchedDraftPos)
            {
                if (draftPo.Items.Count == 0)
                {
                    throw new PurchasingConflictException(
                        $"Đơn hàng nháp {draftPo.Code} không còn dòng vật tư hợp lệ sau khi điều chỉnh KHMH. Vui lòng cập nhật hoặc xóa đơn hàng nháp {draftPo.Code} trước khi duyệt.");
                }
                draftPo.TotalAmount = Math.Round(
                    draftPo.Items.Sum(i => PurchasingMapper.ComputePoLineAmount(i.Ordered, i.PoPrice, i.KgPerUnit)), 2);
                draftPo.UpdatedAt = DateTime.UtcNow;
            }

            foreach (var dl in deletedLines)
            {
                plan.Lines.Remove(dl);
                db.PurchasePlanLines.Remove(dl);
            }
        }

        // Two-phase LineNo update inside tx to avoid IX_purchase_plan_lines_PlanCode_LineNo collisions
        // when lines are deleted or reordered (e.g. MaterialSortOrder).
        var needsLineNoPhase = deletedLines.Count > 0;
        if (!needsLineNoPhase)
        {
            for (var idx = 0; idx < validatedLines.Count; idx++)
            {
                if (validatedLines[idx].PlanLineId is int existingId
                    && existingById.TryGetValue(existingId, out var existing)
                    && existing.LineNo != idx + 1)
                {
                    needsLineNoPhase = true;
                    break;
                }
            }
        }

        if (needsLineNoPhase)
        {
            for (var idx = 0; idx < validatedLines.Count; idx++)
            {
                if (validatedLines[idx].PlanLineId is int existingId
                    && existingById.TryGetValue(existingId, out var existing))
                {
                    existing.LineNo = -(idx + 1);
                }
            }
            // Phase 1 flush: deletes removed lines, severs PO FKs, moves surviving LineNo out of 1..N.
            await db.SaveChangesAsync(ct);
        }

        // IN-PLACE reconciliation: update matched lines preserving Id & execution fields; insert new lines.
        var addedLineMap = new List<(int Index, PurchasePlanLine Entity)>();
        for (var idx = 0; idx < validatedLines.Count; idx++)
        {
            var revLine = validatedLines[idx];
            var lineNo = idx + 1;

            if (revLine.PlanLineId is int existingId && existingById.TryGetValue(existingId, out var existing))
            {
                existing.LineNo = lineNo;
                existing.LineType = revLine.LineType;
                existing.SystemName = revLine.SystemName;
                existing.Category = revLine.Category;
                existing.MaterialGroup = revLine.MaterialGroup;
                existing.MaterialCode = revLine.MaterialCode;
                existing.ProductName = revLine.ProductName;
                existing.Spec = revLine.Spec;
                existing.Description = revLine.Description;
                existing.Unit = revLine.Unit;
                existing.Quantity = revLine.Quantity;
                existing.KgPerUnit = revLine.KgPerUnit;
                existing.BudgetUnitPrice = revLine.BudgetUnitPrice;
                existing.BudgetAmount = revLine.BudgetAmount;
                existing.RequiredDate = revLine.RequiredDate;
                existing.ExpectedDeliveryDate = revLine.ExpectedDeliveryDate;
                existing.LineNote = revLine.LineNote;
                existing.ProposalKgPerUnit = revLine.ProposalKgPerUnit;
                existing.ProposalUnitPrice = revLine.ProposalUnitPrice;
                existing.ProposalAmount = revLine.ProposalAmount;
                existing.ProposalSupplierName = revLine.ProposalSupplierName;
                existing.ProposalNote = revLine.ProposalNote;
                existing.ProposalStatus = revLine.ProposalStatus;
                existing.SelectedUnitPrice = revLine.SelectedUnitPrice;
                existing.SelectedKgPerUnit = revLine.SelectedKgPerUnit;
                existing.SelectedAmount = revLine.SelectedAmount;
                existing.SelectedSupplierName = revLine.SelectedSupplierName;
                existing.SelectionReason = revLine.SelectionReason;

                if (existing.OrderedQty == 0m)
                {
                    existing.PurchaseKgPerUnit = revLine.PurchaseKgPerUnit;
                    existing.PurchaseUnitPrice = revLine.PurchaseUnitPrice;
                    existing.PurchaseAmount = revLine.PurchaseAmount;
                    existing.PurchaseSupplierName = revLine.PurchaseSupplierName;
                    existing.PurchaseNote = revLine.PurchaseNote;
                }
            }
            else
            {
                var newLine = new PurchasePlanLine
                {
                    PlanCode = plan.Code,
                    LineNo = lineNo,
                    LineType = revLine.LineType,
                    SystemName = revLine.SystemName,
                    Category = revLine.Category,
                    MaterialGroup = revLine.MaterialGroup,
                    MaterialCode = revLine.MaterialCode,
                    ProductName = revLine.ProductName,
                    Spec = revLine.Spec,
                    Description = revLine.Description,
                    Unit = revLine.Unit,
                    Quantity = revLine.Quantity,
                    KgPerUnit = revLine.KgPerUnit,
                    BudgetUnitPrice = revLine.BudgetUnitPrice,
                    BudgetAmount = revLine.BudgetAmount,
                    ProposalKgPerUnit = revLine.ProposalKgPerUnit,
                    ProposalUnitPrice = revLine.ProposalUnitPrice,
                    ProposalAmount = revLine.ProposalAmount,
                    ProposalSupplierName = revLine.ProposalSupplierName,
                    ProposalNote = revLine.ProposalNote,
                    ProposalStatus = revLine.ProposalStatus,
                    RequiredDate = revLine.RequiredDate,
                    ExpectedDeliveryDate = revLine.ExpectedDeliveryDate,
                    LineNote = revLine.LineNote,
                    PurchaseKgPerUnit = revLine.PurchaseKgPerUnit,
                    PurchaseUnitPrice = revLine.PurchaseUnitPrice,
                    PurchaseAmount = revLine.PurchaseAmount,
                    PurchaseSupplierName = revLine.PurchaseSupplierName,
                    PurchaseNote = revLine.PurchaseNote,
                    SelectedUnitPrice = revLine.SelectedUnitPrice,
                    SelectedKgPerUnit = revLine.SelectedKgPerUnit,
                    SelectedAmount = revLine.SelectedAmount,
                    SelectedSupplierName = revLine.SelectedSupplierName,
                    SelectionReason = revLine.SelectionReason,
                    PurchaseStatus = PurchaseLineStatuses.NotPurchased,
                    OrderedQty = 0m,
                    ReceivedQty = 0m,
                    DefectQty = 0m,
                    FactoryIssuedQty = 0m,
                    GeneralIssuedQty = 0m,
                };
                plan.Lines.Add(newLine);
                addedLineMap.Add((idx, newLine));
            }
        }

        var now = DateTime.UtcNow;
        var actorId = CreatedByResolver.ResolveId(currentUser);
        var actorName = CreatedByResolver.Resolve(currentUser);

        if (revision.Note is not null)
            plan.Note = ClampLength(revision.Note, 2000);
        revision.Reason = ClampLength(revision.Reason, 2000);
        revision.Note = ClampLength(revision.Note, 2000);

        RecalcTotals(plan);
        plan.CurrentRevisionNumber = revision.RevisionNumber;
        plan.UpdatedAt = now;

        revision.Status = PurchasePlanRevisionStatuses.Approved;
        revision.L2ApprovedById = actorId;
        revision.L2ApprovedByName = actorName;
        revision.L2ApprovedAt = now;
        revision.BudgetTotal = plan.BudgetTotal;
        revision.UpdatedAt = now;

        await SyncEstimateOnRevisionApprovedAsync(plan.Code, plan, now, ct);

        // Phase 2 flush: writes final LineNo, new lines, estimate sync, and revision approval.
        await db.SaveChangesAsync(ct);

        // Sync material ceiling AFTER Phase 2 SaveChangesAsync so DB reflects updated lines.
        await MaterialCeilingSync.ApplyFromPlanAsync(db, plan.Code, ct);

        if (addedLineMap.Count > 0)
        {
            foreach (var (idx, entity) in addedLineMap)
            {
                validatedLines[idx] = validatedLines[idx] with { PlanLineId = entity.Id, LineNo = entity.LineNo };
            }
            revision.LinesJson = JsonSerializer.Serialize(validatedLines, PlanRevisionJsonOptions);
        }

        if (addedLineMap.Count > 0 || db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);

        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Duyệt cấp 2 & áp dụng bản điều chỉnh v{revision.RevisionNumber} cho [{plan.Code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: plan.Code), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToPlanRevisionDto(revision, baselineLines, plan.Lines.ToDictionary(l => l.Id), sortPlan);
    }

    public async Task<PurchasePlanRevisionDto?> RejectRevisionAsync(
        string code, int revisionId, string? reason, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await TicketCodeAllocator.AcquireNamedLockAsync(db, $"pur_plan_{trimmed}", ct);

        var plan = await db.PurchasePlans.AsNoTracking()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is null) return null;

        var revision = await db.PurchasePlanRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PlanCode == trimmed, ct);
        if (revision is null) return null;

        var isPending = revision.Status is PurchasePlanRevisionStatuses.PendingL1
            or PurchasePlanRevisionStatuses.PendingL2;
        if (!isPending)
            throw new PurchasingConflictException("Chỉ từ chối được bản điều chỉnh đang chờ duyệt cấp 1 hoặc cấp 2.");

        var now = DateTime.UtcNow;
        revision.Status = PurchasePlanRevisionStatuses.Rejected;
        revision.RejectedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        revision.RejectedByName = CurrentPlanActorName();
        revision.RejectedAt = now;
        revision.RejectReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        revision.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Từ chối bản điều chỉnh v{revision.RevisionNumber} cho [{trimmed}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: trimmed), ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        return ToPlanRevisionDto(revision, BuildPlanBaselineLines(plan.Lines), plan.Lines.ToDictionary(l => l.Id), sortPlan);
    }

    public async Task<bool> DeleteRevisionAsync(
        string code, int revisionId, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        var plan = await db.PurchasePlans.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Code == trimmed, ct);
        if (plan is not null)
            EnsureCanAccessPlanScope(plan, "purchasing.plans.update", "purchasing.factory.update");

        var revision = await db.PurchasePlanRevisions
            .FirstOrDefaultAsync(r => r.Id == revisionId && r.PlanCode == trimmed, ct);
        if (revision is null) return false;

        var canDelete = revision.Status is PurchasePlanRevisionStatuses.Draft
            or PurchasePlanRevisionStatuses.Rejected;
        if (!canDelete)
            throw new PurchasingConflictException("Chỉ xóa được bản điều chỉnh ở trạng thái nháp hoặc bị từ chối.");

        db.PurchasePlanRevisions.Remove(revision);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private string? CurrentPlanActorName() =>
        currentUser.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(currentUser.Name) ? currentUser.Email : currentUser.Name)
            : null;

    private static void EnsurePlanAllowsInPlaceRevision(PurchasePlan plan)
    {
        if (string.Equals(plan.Status, PurchasePlanStatuses.Superseded, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(plan.SupersededByPlanCode))
            throw new PurchasingConflictException("Không thể điều chỉnh kế hoạch đã bị thay thế (superseded).");

        var allowed = string.Equals(plan.Status, PurchasePlanStatuses.Approved, StringComparison.OrdinalIgnoreCase)
            || string.Equals(plan.Status, PurchasePlanStatuses.ActiveLegacy, StringComparison.OrdinalIgnoreCase);
        if (!allowed)
            throw new PurchasingConflictException("Chỉ tạo/áp dụng bản điều chỉnh cho kế hoạch đã duyệt.");
    }

    private async Task<List<PurchasePlanRevisionLineDto>> ValidateAndBuildPlanRevisionLinesAsync(
        PurchasePlan plan,
        IReadOnlyList<UpdatePurchasePlanRevisionLineRequest> requestLines,
        CancellationToken ct)
    {
        var existingById = plan.Lines.ToDictionary(l => l.Id);

        var reqIds = requestLines
            .Where(l => l.PlanLineId.HasValue)
            .Select(l => l.PlanLineId!.Value)
            .ToList();
        if (reqIds.GroupBy(id => id).Any(g => g.Count() > 1))
            throw new PurchasingConflictException("Mỗi dòng kế hoạch chỉ được xuất hiện một lần trong bản điều chỉnh.");

        foreach (var id in reqIds)
        {
            if (!existingById.ContainsKey(id))
                throw new PurchasingConflictException($"Không tìm thấy dòng kế hoạch #{id} thuộc phiếu {plan.Code}.");
        }

        // Collect material/service codes that need catalog verification (added lines or changed MaterialCode/LineType).
        var codesToVerify = new List<(string? Code, string LineType, int LineNo)>();
        for (var i = 0; i < requestLines.Count; i++)
        {
            var req = requestLines[i];
            var lineNo = i + 1;
            var lineType = PurchasePlanLineTypes.IsValid(req.LineType)
                ? req.LineType!
                : PurchasePlanLineTypes.Material;

            if (req.PlanLineId is int eid && existingById.TryGetValue(eid, out var live))
            {
                var reqMat = string.IsNullOrWhiteSpace(req.MaterialCode) ? null : req.MaterialCode.Trim();
                var liveMat = string.IsNullOrWhiteSpace(live.MaterialCode) ? null : live.MaterialCode.Trim();
                var matChanged = !string.Equals(reqMat, liveMat, StringComparison.OrdinalIgnoreCase);
                var typeChanged = !string.Equals(lineType, live.LineType ?? PurchasePlanLineTypes.Material, StringComparison.OrdinalIgnoreCase);
                if (matChanged || typeChanged)
                    codesToVerify.Add((reqMat, lineType, lineNo));
            }
            else
            {
                codesToVerify.Add((req.MaterialCode?.Trim(), lineType, lineNo));
            }
        }

        Dictionary<string, Material> materialsByCode = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, ServiceExpenseItem> serviceItemsByCode = new Dictionary<string, ServiceExpenseItem>(StringComparer.OrdinalIgnoreCase);
        if (codesToVerify.Count > 0)
        {
            var allVerifyCodes = codesToVerify
                .Select(x => x.Code)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .ToList();
            serviceItemsByCode = await LoadServiceExpenseItemsByCodesAsync(allVerifyCodes, ct);

            var matVerifyCodes = codesToVerify
                .Where(x =>
                {
                    if (!string.IsNullOrEmpty(x.Code) && serviceItemsByCode.ContainsKey(x.Code))
                        return false;
                    return x.LineType == PurchasePlanLineTypes.Material;
                })
                .Select(x => x.Code)
                .ToList();
            materialsByCode = await LoadMaterialsByCodesAsync(matVerifyCodes, ct);

            ValidateMissingMaterials(
                codesToVerify.Select(x => (x.Code, (string?)x.LineType, x.LineNo)),
                materialsByCode,
                serviceItemsByCode);
        }

        var categoriesById = await LoadCategoriesByIdAsync(materialsByCode.Count > 0, ct);

        var keptIds = reqIds.ToHashSet();
        var deletedLines = plan.Lines.Where(l => !keptIds.Contains(l.Id)).ToList();

        if (deletedLines.Count > 0)
        {
            foreach (var dl in deletedLines)
            {
                if (dl.OrderedQty > 0 || dl.ReceivedQty > 0 || dl.DefectQty > 0 || dl.FactoryIssuedQty > 0 || dl.GeneralIssuedQty > 0)
                    throw new PurchasingConflictException(
                        $"Không thể xóa dòng '{dl.ProductName}' vì đã phát sinh đặt hàng, nhận hàng, hàng lỗi hoặc cấp vật tư.");
            }

            var deletedIds = deletedLines.Select(l => l.Id).ToList();
            var blockingPo = await db.PurchaseOrderItems.AsNoTracking()
                .Include(i => i.PurchaseOrder)
                .Where(i => i.PlanLineId.HasValue && deletedIds.Contains(i.PlanLineId.Value))
                .Where(i => i.PurchaseOrder != null
                            && i.PurchaseOrder.DeletedAt == null
                            && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled
                            && i.PurchaseOrder.ApprovalStatus != PurchaseOrderApprovalStatuses.Rejected
                            && !(i.PurchaseOrder.ApprovalStatus == PurchaseOrderApprovalStatuses.Draft
                                 && i.PurchaseOrder.OrderPlacementStatus == PurchaseOrderPlacementStatuses.NotPlaced))
                .Select(i => new { i.PlanLineId, i.PoCode, i.PurchaseOrder.ApprovalStatus })
                .FirstOrDefaultAsync(ct);

            if (blockingPo is not null)
            {
                var lineName = blockingPo.PlanLineId is int lid && existingById.TryGetValue(lid, out var dl)
                    ? dl.ProductName
                    : $"#{blockingPo.PlanLineId}";
                throw new PurchasingConflictException(
                    $"Không thể xóa dòng '{lineName}' vì đang được tham chiếu bởi đơn mua hàng {blockingPo.PoCode} ({blockingPo.ApprovalStatus}).");
            }
        }

        var result = new List<PurchasePlanRevisionLineDto>(requestLines.Count);
        for (var i = 0; i < requestLines.Count; i++)
        {
            var req = requestLines[i];
            var lineNo = i + 1;
            var rawCode = string.IsNullOrWhiteSpace(req.MaterialCode) ? null : req.MaterialCode.Trim();
            ServiceExpenseItem? serviceItem = null;
            var isServiceItem = rawCode is not null && serviceItemsByCode.TryGetValue(rawCode, out serviceItem);
            var lineType = isServiceItem
                ? (serviceItem!.Type == "expense" ? PurchasePlanLineTypes.Expense : PurchasePlanLineTypes.Service)
                : (PurchasePlanLineTypes.IsValid(req.LineType) ? req.LineType! : PurchasePlanLineTypes.Material);

            var qty = req.Quantity;
            if (qty <= 0)
            {
                if (lineType != PurchasePlanLineTypes.Material)
                    qty = 1m;
                else
                    throw new PurchasingConflictException($"Dòng {lineNo}: Số lượng phải lớn hơn 0.");
            }

            ValidateStageUnitPrice(req.BudgetUnitPrice, lineNo, "dự toán");
            ValidateStageUnitPrice(req.ProposalUnitPrice, lineNo, "đề xuất");
            ValidateStageUnitPrice(req.PurchaseUnitPrice, lineNo, "mua hàng");
            ValidateStageUnitPrice(req.SelectedUnitPrice, lineNo, "chọn NCC");

            Material? material = null;
            if (rawCode is not null && lineType == PurchasePlanLineTypes.Material && materialsByCode.TryGetValue(rawCode, out var mat))
                material = mat;

            decimal orderedQty = 0m, receivedQty = 0m, defectQty = 0m, factoryIssuedQty = 0m, generalIssuedQty = 0m;
            PurchasePlanLine? liveLine = null;
            if (req.PlanLineId is int eid && existingById.TryGetValue(eid, out var live))
            {
                liveLine = live;
                orderedQty = live.OrderedQty;
                receivedQty = live.ReceivedQty;
                defectQty = live.DefectQty;
                factoryIssuedQty = live.FactoryIssuedQty;
                generalIssuedQty = live.GeneralIssuedQty;

                var hasExecution = orderedQty > 0 || receivedQty > 0 || defectQty > 0 || factoryIssuedQty > 0 || generalIssuedQty > 0;
                if (hasExecution)
                {
                    var liveMat = string.IsNullOrWhiteSpace(live.MaterialCode) ? null : live.MaterialCode.Trim();
                    if (!string.Equals(rawCode, liveMat, StringComparison.OrdinalIgnoreCase))
                        throw new PurchasingConflictException(
                            $"Không thể đổi mã vật tư của dòng '{live.ProductName}' vì đã phát sinh đặt hàng, nhận hàng, hàng lỗi hoặc cấp vật tư.");

                    var liveType = live.LineType ?? PurchasePlanLineTypes.Material;
                    if (!string.Equals(lineType, liveType, StringComparison.OrdinalIgnoreCase))
                        throw new PurchasingConflictException(
                            $"Không thể đổi loại dòng của '{live.ProductName}' vì đã phát sinh đặt hàng, nhận hàng, hàng lỗi hoặc cấp vật tư.");
                }

                var minByOrderAndIssue = orderedQty + factoryIssuedQty + generalIssuedQty;
                if (qty < minByOrderAndIssue)
                    throw new PurchasingConflictException(
                        $"Dòng '{live.ProductName}': số lượng điều chỉnh ({qty:G29}) không được nhỏ hơn SL đã đặt + đã cấp kho ({minByOrderAndIssue:G29}).");

                var minByReceiveAndDefect = receivedQty + defectQty;
                if (qty < minByReceiveAndDefect)
                    throw new PurchasingConflictException(
                        $"Dòng '{live.ProductName}': số lượng điều chỉnh ({qty:G29}) không được nhỏ hơn SL đã nhận + hàng lỗi ({minByReceiveAndDefect:G29}).");
            }

            var productName = req.ProductName?.Trim();
            if (string.IsNullOrWhiteSpace(productName))
            {
                if (material is not null) productName = material.MaterialName;
                else if (serviceItem is not null) productName = serviceItem.Name;
                else if (req.PlanLineId is int nameId && existingById.TryGetValue(nameId, out var nameLive))
                    productName = nameLive.ProductName;
            }
            if (string.IsNullOrWhiteSpace(productName))
                throw new PurchasingConflictException($"Dòng {lineNo}: Tên vật tư/dịch vụ là bắt buộc.");

            var unit = req.Unit?.Trim();
            if (string.IsNullOrWhiteSpace(unit))
            {
                if (material is not null) unit = material.Unit;
                else if (serviceItem is not null) unit = serviceItem.Unit;
                else if (req.PlanLineId is int unitId && existingById.TryGetValue(unitId, out var unitLive))
                    unit = unitLive.Unit;
            }
            if (string.IsNullOrWhiteSpace(unit))
                unit = lineType == PurchasePlanLineTypes.Expense ? "Gói" : "Hệ";

            decimal? budgetAmount = req.BudgetAmount.HasValue
                ? Math.Round(req.BudgetAmount.Value, 2)
                : ComputeStageAmount(qty, req.BudgetUnitPrice, req.KgPerUnit);

            var proposalAmount = ComputeStageAmount(qty, req.ProposalUnitPrice, req.ProposalKgPerUnit ?? req.KgPerUnit, req.ProposalAmount);
            var selectedAmount = ComputeStageAmount(qty, req.SelectedUnitPrice, req.SelectedKgPerUnit ?? req.KgPerUnit, req.SelectedAmount);

            decimal? purchaseKgPerUnit;
            decimal? purchaseUnitPrice;
            decimal? purchaseAmount;
            string? purchaseSupplierName;
            string? purchaseNote;
            if (liveLine is not null && liveLine.OrderedQty > 0m)
            {
                // Preserve actual PO-derived purchase pricing/supplier when line already has placed orders.
                purchaseKgPerUnit = liveLine.PurchaseKgPerUnit;
                purchaseUnitPrice = liveLine.PurchaseUnitPrice;
                purchaseAmount = liveLine.PurchaseAmount;
                purchaseSupplierName = liveLine.PurchaseSupplierName;
                purchaseNote = liveLine.PurchaseNote;
            }
            else
            {
                purchaseKgPerUnit = req.PurchaseKgPerUnit;
                purchaseUnitPrice = req.PurchaseUnitPrice;
                purchaseAmount = ComputeStageAmount(qty, req.PurchaseUnitPrice, req.PurchaseKgPerUnit ?? req.KgPerUnit, req.PurchaseAmount);
                purchaseSupplierName = TrimOrNull(req.PurchaseSupplierName);
                purchaseNote = TrimOrNull(req.PurchaseNote);
            }

            var shouldApplyCatalogFallback =
                liveLine is null
                || !string.Equals(liveLine.MaterialCode?.Trim(), req.MaterialCode?.Trim(), StringComparison.OrdinalIgnoreCase);

            var category = !string.IsNullOrWhiteSpace(req.Category)
                ? req.Category.Trim()
                : (shouldApplyCatalogFallback ? ResolveCatalogCategory(material, categoriesById) : null);
            var materialGroup = !string.IsNullOrWhiteSpace(req.MaterialGroup)
                ? req.MaterialGroup.Trim()
                : (shouldApplyCatalogFallback ? ResolveCatalogMaterialGroup(material, categoriesById) : null);
            var spec = !string.IsNullOrWhiteSpace(req.Spec)
                ? req.Spec.Trim()
                : (shouldApplyCatalogFallback ? ResolveCatalogSpec(material) : null);
            var description = !string.IsNullOrWhiteSpace(req.Description)
                ? req.Description.Trim()
                : (shouldApplyCatalogFallback ? ResolveCatalogDescription(material, serviceItem) : null);

            result.Add(new PurchasePlanRevisionLineDto(
                PlanLineId: req.PlanLineId,
                LineNo: lineNo,
                LineType: lineType,
                SystemName: ClampLength(req.SystemName, 200),
                Category: ClampLength(category, 200),
                MaterialCode: ClampLength(rawCode, 100),
                ProductName: ClampLength(productName, 500)!,
                Spec: ClampLength(spec, 1000),
                Description: ClampLength(description, 2000),
                Unit: ClampLength(unit, 50)!,
                Quantity: qty,
                KgPerUnit: req.KgPerUnit,
                BudgetUnitPrice: req.BudgetUnitPrice,
                BudgetAmount: budgetAmount,
                RequiredDate: req.RequiredDate,
                ExpectedDeliveryDate: req.ExpectedDeliveryDate,
                LineNote: ClampLength(req.LineNote, 2000),
                OrderedQty: orderedQty,
                ReceivedQty: receivedQty,
                DefectQty: defectQty,
                FactoryIssuedQty: factoryIssuedQty,
                ProposalKgPerUnit: req.ProposalKgPerUnit,
                ProposalUnitPrice: req.ProposalUnitPrice,
                ProposalAmount: proposalAmount,
                ProposalSupplierName: ClampLength(req.ProposalSupplierName, 300),
                ProposalNote: ClampLength(req.ProposalNote, 2000),
                ProposalStatus: ClampLength(req.ProposalStatus, 100),
                PurchaseKgPerUnit: purchaseKgPerUnit,
                PurchaseUnitPrice: purchaseUnitPrice,
                PurchaseAmount: purchaseAmount,
                PurchaseSupplierName: ClampLength(purchaseSupplierName, 300),
                PurchaseNote: ClampLength(purchaseNote, 2000),
                SelectedUnitPrice: req.SelectedUnitPrice,
                SelectedKgPerUnit: req.SelectedKgPerUnit,
                SelectedAmount: selectedAmount,
                SelectedSupplierName: ClampLength(req.SelectedSupplierName, 300),
                SelectionReason: ClampLength(req.SelectionReason, 1000),
                GeneralIssuedQty: generalIssuedQty,
                MaterialGroup: ClampLength(materialGroup, 200)));
        }

        return result;
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ClampLength(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static void ValidateStageUnitPrice(decimal? unitPrice, int lineNo, string stageLabel)
    {
        if (unitPrice is not decimal price) return;
        if (price < 0m)
            throw new PurchasingConflictException($"Dòng {lineNo}: Đơn giá {stageLabel} không được âm.");
        if (price > PurchasingMoneyLimits.MaxUnitPrice)
            throw new PurchasingConflictException(
                $"Dòng {lineNo}: Đơn giá {stageLabel} không được vượt {PurchasingMoneyLimits.MaxUnitPrice:N0} đ.");
    }

    private static decimal? ComputeStageAmount(
        decimal qty,
        decimal? unitPrice,
        decimal? kgPerUnit,
        decimal? fallbackAmount = null) =>
        unitPrice.HasValue
            ? Math.Round(qty * (kgPerUnit is > 0m ? kgPerUnit.Value : 1m) * unitPrice.Value, 2)
            : fallbackAmount is >= 0m
                ? Math.Round(fallbackAmount.Value, 2)
                : null;

    private static List<PurchasePlanRevisionLineDto> BuildPlanBaselineLines(IEnumerable<PurchasePlanLine> lines) =>
        lines.OrderBy(l => l.LineNo).Select(l => new PurchasePlanRevisionLineDto(
            PlanLineId: l.Id,
            LineNo: l.LineNo,
            LineType: l.LineType ?? PurchasePlanLineTypes.Material,
            SystemName: l.SystemName,
            Category: l.Category,
            MaterialCode: l.MaterialCode,
            ProductName: l.ProductName,
            Spec: l.Spec,
            Description: l.Description,
            Unit: l.Unit,
            Quantity: l.Quantity,
            KgPerUnit: l.KgPerUnit,
            BudgetUnitPrice: l.BudgetUnitPrice,
            BudgetAmount: l.BudgetAmount,
            RequiredDate: l.RequiredDate,
            ExpectedDeliveryDate: l.ExpectedDeliveryDate,
            LineNote: l.LineNote,
            OrderedQty: l.OrderedQty,
            ReceivedQty: l.ReceivedQty,
            DefectQty: l.DefectQty,
            FactoryIssuedQty: l.FactoryIssuedQty,
            ProposalKgPerUnit: l.ProposalKgPerUnit,
            ProposalUnitPrice: l.ProposalUnitPrice,
            ProposalAmount: l.ProposalAmount,
            ProposalSupplierName: l.ProposalSupplierName,
            ProposalNote: l.ProposalNote,
            ProposalStatus: l.ProposalStatus,
            PurchaseKgPerUnit: l.PurchaseKgPerUnit,
            PurchaseUnitPrice: l.PurchaseUnitPrice,
            PurchaseAmount: l.PurchaseAmount,
            PurchaseSupplierName: l.PurchaseSupplierName,
            PurchaseNote: l.PurchaseNote,
            SelectedUnitPrice: l.SelectedUnitPrice,
            SelectedKgPerUnit: l.SelectedKgPerUnit,
            SelectedAmount: l.SelectedAmount,
            SelectedSupplierName: l.SelectedSupplierName,
            SelectionReason: l.SelectionReason,
            GeneralIssuedQty: l.GeneralIssuedQty,
            MaterialGroup: l.MaterialGroup)).ToList();

    private static List<PurchasePlanRevisionLineDto> DeserializePlanRevisionLines(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<PurchasePlanRevisionLineDto>>(json, PlanRevisionJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            throw new PurchasingConflictException("Dữ liệu chi tiết dòng bản điều chỉnh KHMH không hợp lệ.");
        }
    }

    private static List<PurchasePlanRevisionLineDiffDto> ComputePlanRevisionDiff(
        IReadOnlyList<PurchasePlanRevisionLineDto> baseline,
        IReadOnlyList<PurchasePlanRevisionLineDto> current)
    {
        var baseById = baseline
            .Where(l => l.PlanLineId.HasValue)
            .GroupBy(l => l.PlanLineId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var currentIds = new HashSet<int>();
        var diffs = new List<PurchasePlanRevisionLineDiffDto>();

        foreach (var line in current)
        {
            if (line.PlanLineId is int id && baseById.TryGetValue(id, out var prev))
            {
                currentIds.Add(id);
                var modified = prev.Quantity != line.Quantity
                    || prev.BudgetUnitPrice != line.BudgetUnitPrice
                    || prev.BudgetAmount != line.BudgetAmount
                    || prev.KgPerUnit != line.KgPerUnit
                    || prev.ProposalUnitPrice != line.ProposalUnitPrice
                    || prev.ProposalAmount != line.ProposalAmount
                    || prev.SelectedUnitPrice != line.SelectedUnitPrice
                    || prev.SelectedAmount != line.SelectedAmount
                    || prev.PurchaseUnitPrice != line.PurchaseUnitPrice
                    || prev.PurchaseAmount != line.PurchaseAmount
                    || !string.Equals(prev.MaterialCode ?? string.Empty, line.MaterialCode ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(prev.LineType ?? string.Empty, line.LineType ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(prev.ProductName ?? string.Empty, line.ProductName ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(prev.LineNote ?? string.Empty, line.LineNote ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(prev.MaterialGroup ?? string.Empty, line.MaterialGroup ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(prev.ProposalSupplierName ?? string.Empty, line.ProposalSupplierName ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(prev.SelectedSupplierName ?? string.Empty, line.SelectedSupplierName ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(prev.PurchaseSupplierName ?? string.Empty, line.PurchaseSupplierName ?? string.Empty, StringComparison.Ordinal);

                diffs.Add(new PurchasePlanRevisionLineDiffDto(
                    ChangeType: modified ? PurchasePlanRevisionChangeTypes.Modified : PurchasePlanRevisionChangeTypes.Unchanged,
                    PlanLineId: id,
                    MaterialCode: line.MaterialCode,
                    ProductName: line.ProductName,
                    Unit: line.Unit,
                    BeforeQuantity: prev.Quantity,
                    AfterQuantity: line.Quantity,
                    BeforeBudgetUnitPrice: prev.BudgetUnitPrice,
                    AfterBudgetUnitPrice: line.BudgetUnitPrice,
                    BeforeBudgetAmount: prev.BudgetAmount,
                    AfterBudgetAmount: line.BudgetAmount,
                    BeforeLineType: prev.LineType,
                    AfterLineType: line.LineType,
                    BeforeLineNote: prev.LineNote,
                    AfterLineNote: line.LineNote,
                    BeforeMaterialGroup: prev.MaterialGroup,
                    AfterMaterialGroup: line.MaterialGroup));
            }
            else
            {
                diffs.Add(new PurchasePlanRevisionLineDiffDto(
                    ChangeType: PurchasePlanRevisionChangeTypes.Added,
                    PlanLineId: line.PlanLineId,
                    MaterialCode: line.MaterialCode,
                    ProductName: line.ProductName,
                    Unit: line.Unit,
                    BeforeQuantity: null,
                    AfterQuantity: line.Quantity,
                    BeforeBudgetUnitPrice: null,
                    AfterBudgetUnitPrice: line.BudgetUnitPrice,
                    BeforeBudgetAmount: null,
                    AfterBudgetAmount: line.BudgetAmount,
                    BeforeLineType: null,
                    AfterLineType: line.LineType,
                    BeforeLineNote: null,
                    AfterLineNote: line.LineNote,
                    BeforeMaterialGroup: null,
                    AfterMaterialGroup: line.MaterialGroup));
            }
        }

        foreach (var prev in baseline)
        {
            if (prev.PlanLineId is int id && !currentIds.Contains(id))
            {
                diffs.Add(new PurchasePlanRevisionLineDiffDto(
                    ChangeType: PurchasePlanRevisionChangeTypes.Removed,
                    PlanLineId: id,
                    MaterialCode: prev.MaterialCode,
                    ProductName: prev.ProductName,
                    Unit: prev.Unit,
                    BeforeQuantity: prev.Quantity,
                    AfterQuantity: null,
                    BeforeBudgetUnitPrice: prev.BudgetUnitPrice,
                    AfterBudgetUnitPrice: null,
                    BeforeBudgetAmount: prev.BudgetAmount,
                    AfterBudgetAmount: null,
                    BeforeLineType: prev.LineType,
                    AfterLineType: null,
                    BeforeLineNote: prev.LineNote,
                    AfterLineNote: null,
                    BeforeMaterialGroup: prev.MaterialGroup,
                    AfterMaterialGroup: null));
            }
        }

        return diffs;
    }

    private static PurchasePlanRevisionDto ToPlanRevisionDto(
        PurchasePlanRevision r,
        IReadOnlyList<PurchasePlanRevisionLineDto> baselineLines,
        IReadOnlyDictionary<int, PurchasePlanLine> liveById,
        MaterialSortOrderPlan? sortPlan = null)
    {
        var rawLines = DeserializePlanRevisionLines(r.LinesJson);
        var enrichedLines = rawLines.Select(l =>
        {
            if (l.PlanLineId is int id && liveById.TryGetValue(id, out var live))
            {
                return l with
                {
                    OrderedQty = live.OrderedQty,
                    ReceivedQty = live.ReceivedQty,
                    DefectQty = live.DefectQty,
                    FactoryIssuedQty = live.FactoryIssuedQty,
                    GeneralIssuedQty = live.GeneralIssuedQty,
                };
            }
            return l;
        }).ToList();

        if (sortPlan is { HasActiveRules: true })
        {
            enrichedLines = sortPlan
                .Sort(
                    enrichedLines,
                    l => l.MaterialCode,
                    l => MaterialSortOrderPlan.IsNonMaterialLine(l.LineType, l.MaterialCode))
                .Select((l, idx) => l with { LineNo = idx + 1 })
                .ToList();
        }

        var diffs = ComputePlanRevisionDiff(baselineLines, enrichedLines);

        return new PurchasePlanRevisionDto(
            r.Id,
            r.PlanCode,
            r.RevisionNumber,
            r.Status,
            r.Reason,
            r.Note,
            r.BudgetTotal,
            r.PreviousBudgetTotal,
            enrichedLines,
            diffs,
            r.CreatedById,
            r.CreatedByName,
            r.CreatedAt,
            r.SubmittedById,
            r.SubmittedByName,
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
            r.UpdatedAt);
    }
}
