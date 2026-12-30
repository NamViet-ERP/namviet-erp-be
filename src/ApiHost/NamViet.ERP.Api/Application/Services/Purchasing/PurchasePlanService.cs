using FluentValidation;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface IPurchasePlanService
{
    Task<PurchasePlanPagedResponse> ListAsync(
        int page,
        int pageSize,
        string? code,
        string? projectCode,
        string? status,
        string? search,
        DateOnly? dateFrom,
        DateOnly? dateTo,
        string? kind = null,
        bool orderableOnly = false,
        bool groupByRoot = false,
        string? targetScope = null,
        CancellationToken ct = default);

    Task<PurchasePlanDetailDto?> GetByCodeAsync(string code, CancellationToken ct = default);
    Task<PurchasePlanDetailDto> CreateAsync(CreatePurchasePlanRequest request, CancellationToken ct = default);
    Task<PurchasePlanDetailDto?> UpdateAsync(string code, UpdatePurchasePlanRequest request, CancellationToken ct = default);
    Task<bool> DeleteAsync(string code, CancellationToken ct = default);
    Task<PurchasePlanDetailDto> ConfirmImportAsync(ConfirmPurchasePlanImportRequest request, CancellationToken ct = default);
    Task<PurchasePlanDetailDto?> SubmitAsync(string code, CancellationToken ct = default);
    Task<PurchasePlanDetailDto?> ApproveL1Async(string code, CancellationToken ct = default);
    Task<PurchasePlanDetailDto?> ApproveL2Async(string code, CancellationToken ct = default);
    Task<PurchasePlanDetailDto?> UnapproveAsync(string code, CancellationToken ct = default);
    Task<PurchasePlanDetailDto?> RejectAsync(string code, RejectPurchasePlanRequest request, CancellationToken ct = default);
    Task<PurchasePlanDetailDto> RemakeAsync(string code, CancellationToken ct = default);
    Task<PurchasePlanDetailDto> ReviseAsync(string code, CancellationToken ct = default);
    Task<IReadOnlyList<PurchasePlanRevisionDto>?> ListRevisionsAsync(string code, CancellationToken ct = default);
    Task<PurchasePlanRevisionDto?> CreateRevisionAsync(string code, CreatePurchasePlanRevisionRequest? request, CancellationToken ct = default);
    Task<PurchasePlanRevisionDto?> UpdateRevisionAsync(string code, int revisionId, UpdatePurchasePlanRevisionRequest request, CancellationToken ct = default);
    Task<PurchasePlanRevisionDto?> SubmitRevisionAsync(string code, int revisionId, CancellationToken ct = default);
    Task<PurchasePlanRevisionDto?> ApproveRevisionL1Async(string code, int revisionId, CancellationToken ct = default);
    Task<PurchasePlanRevisionDto?> ApproveRevisionL2Async(string code, int revisionId, CancellationToken ct = default);
    Task<PurchasePlanRevisionDto?> RejectRevisionAsync(string code, int revisionId, string? reason, CancellationToken ct = default);
    Task<bool> DeleteRevisionAsync(string code, int revisionId, CancellationToken ct = default);
    void RecalcTotals(PurchasePlan plan);
    /// <summary>Đồng bộ cột Tổng chi (PaidTotal) từ các PO đã thanh toán.</summary>
    Task SyncPaidTotalAsync(string planCode, CancellationToken ct = default);
    /// <summary>So sánh kế hoạch vs thực tế (đã đặt / đã nhận) để cảnh báo lệch.</summary>
    Task<IReadOnlyList<PurchasePlanVarianceDto>> GetVarianceAsync(
        string? planCode = null,
        string? projectCode = null,
        CancellationToken ct = default);
}

public sealed partial class PurchasePlanService(
    WarehouseDbContext db,
    IPurchasePlanCodeGenerator codeGenerator,
    ICurrentUser currentUser,
    IActivityEventWriter activity,
    IValidator<CreatePurchasePlanRequest> createValidator,
    IValidator<UpdatePurchasePlanRequest> updateValidator,
    IInventoryDomainService? inventory = null,
    IMaterialSortOrderService? materialSortOrder = null) : IPurchasePlanService
{
    private IInventoryDomainService Inventory => inventory ?? new InventoryDomainService(db);
    private IMaterialSortOrderService SortOrderService => materialSortOrder ?? new MaterialSortOrderService(db, currentUser);

    private bool IsFactoryOnlyCaller(string planPermission, string factoryPermission) =>
        currentUser.IsAuthenticated
        && !AdminRoleCheck.IsAdmin(currentUser, null)
        && !currentUser.HasPermission(planPermission)
        && currentUser.HasPermission(factoryPermission);

    private void EnsureCanAccessPlanScope(PurchasePlan plan, string planPermission, string factoryPermission)
    {
        if (!IsFactoryOnlyCaller(planPermission, factoryPermission))
            return;

        if (!string.Equals(plan.TargetScope, PurchaseTargetScopes.Factory, StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenException(
                $"Bạn chỉ có quyền thao tác đề nghị mua hàng Nhà máy (không có quyền truy cập kế hoạch dự án '{plan.Code}').");
    }

    public async Task<PurchasePlanPagedResponse> ListAsync(
        int page,
        int pageSize,
        string? code,
        string? projectCode,
        string? status,
        string? search,
        DateOnly? dateFrom,
        DateOnly? dateTo,
        string? kind = null,
        bool orderableOnly = false,
        bool groupByRoot = false,
        string? targetScope = null,
        CancellationToken ct = default)
    {
        (page, pageSize) = Paging.Normalize(page, pageSize);

        var q = db.PurchasePlans.AsNoTracking().Include(p => p.Project).AsQueryable();

        if (IsFactoryOnlyCaller("purchasing.plans.view", "purchasing.factory.view"))
            q = q.Where(p => p.TargetScope == PurchaseTargetScopes.Factory);

        if (!string.IsNullOrWhiteSpace(targetScope))
        {
            var scope = targetScope.Trim();
            if (!PurchaseTargetScopes.IsValid(scope))
                throw new PurchasingConflictException($"Phạm vi kế hoạch không hợp lệ: {scope}.");
            var normalizedScope = PurchaseTargetScopes.Normalize(scope);
            q = q.Where(p => p.TargetScope == normalizedScope);
        }

        if (!string.IsNullOrWhiteSpace(kind))
        {
            var k = kind.Trim();
            if (!PurchasePlanKinds.IsValid(k))
                throw new PurchasingConflictException($"Loại phiếu không hợp lệ: {k}.");
            q = q.Where(p => p.Kind == k);
        }

        var foldedCode = VietnameseTextSearch.Fold(code);
        if (foldedCode.Length > 0)
            q = q.Where(p => VietnameseTextSearch.Fold(p.Code).Contains(foldedCode));
        if (!string.IsNullOrWhiteSpace(projectCode))
            q = q.Where(p => p.ProjectCode == projectCode.Trim());
        if (!string.IsNullOrWhiteSpace(status))
        {
            var st = status.Trim();
            var lower = st.ToLowerInvariant();
            if (lower is PurchasePlanStatuses.Draft
                or PurchasePlanStatuses.PendingL1
                or PurchasePlanStatuses.PendingL2)
            {
                q = q.Where(p => p.Status == lower
                    || (p.SupersededByPlanCode == null && p.Revisions.Any(r => r.Status == lower)));
            }
            else if (lower == PurchasePlanStatuses.Rejected)
            {
                q = q.Where(p => p.Status == lower
                    || (p.SupersededByPlanCode == null && p.Revisions.Any(r =>
                        r.Status == lower
                        && !p.Revisions.Any(newer => newer.RevisionNumber > r.RevisionNumber))));
            }
            else
            {
                q = q.Where(p => p.Status == st);
            }
        }
        if (dateFrom is not null)
        {
            var from = dateFrom.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            q = q.Where(p => p.CreatedAt >= from);
        }

        if (dateTo is not null)
        {
            var to = dateTo.Value.ToDateTime(new TimeOnly(23, 59, 59), DateTimeKind.Utc);
            q = q.Where(p => p.CreatedAt <= to);
        }

        var s = VietnameseTextSearch.Fold(search);
        if (s.Length > 0)
        {
            q = q.Where(p =>
                VietnameseTextSearch.Fold(p.Code).Contains(s) ||
                VietnameseTextSearch.Fold(p.ProjectCode).Contains(s) ||
                VietnameseTextSearch.Fold(p.Note).Contains(s) ||
                (p.Project != null && VietnameseTextSearch.Fold(p.Project.ProjectName).Contains(s)));
        }

        // Chỉ phiếu đã duyệt còn ít nhất 1 dòng Quantity > OrderedQty + FactoryIssuedQty + GeneralIssuedQty (còn đặt được).
        if (orderableOnly)
            q = q.Where(p =>
                (p.Status == PurchasePlanStatuses.Approved || p.Status == PurchasePlanStatuses.ActiveLegacy)
                && p.Lines.Any(l => l.Quantity > l.OrderedQty + l.FactoryIssuedQty + l.GeneralIssuedQty));

        if (groupByRoot && string.IsNullOrWhiteSpace(status) && !orderableOnly)
        {
            var candidates = await q
                .Select(p => new
                {
                    p.Code,
                    RootKey = p.RootPlanCode ?? p.Code,
                    p.Kind,
                    p.RevisionNumber,
                    p.Status,
                    p.IsLatestRevision,
                    p.CreatedAt,
                })
                .ToListAsync(ct);

            var representatives = candidates
                .GroupBy(p => p.RootKey)
                .Select(g => g
                    .OrderByDescending(p =>
                        p.IsLatestRevision &&
                        (p.Status == PurchasePlanStatuses.Approved ||
                         p.Status == PurchasePlanStatuses.ActiveLegacy ||
                         p.Status == PurchasePlanStatuses.Closed))
                    .ThenByDescending(p => p.RevisionNumber)
                    .ThenByDescending(p => p.CreatedAt)
                    .First())
                .OrderByDescending(p => p.CreatedAt)
                .ToList();

            var groupedTotal = representatives.Count;
            var groupedTotalPages = Math.Max(1, (int)Math.Ceiling(groupedTotal / (double)pageSize));
            var pagedReps = representatives
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            if (pagedReps.Count == 0)
            {
                return new PurchasePlanPagedResponse([], groupedTotal, page, pageSize, groupedTotalPages);
            }

            var repCodes = pagedReps.Select(r => r.Code).ToList();
            var pagedRootKeys = pagedReps.Select(r => r.RootKey).Distinct().ToList();

            var plansByCode = await db.PurchasePlans.AsNoTracking()
                .Include(p => p.Project)
                .Where(p => repCodes.Contains(p.Code))
                .ToDictionaryAsync(p => p.Code, ct);

            var groupedPaidByPlan = await LoadPaidTotalsByPlanCodesAsync(repCodes, ct);
            var groupedUsedPlans = await LoadUsedPlanCodesAsync(plansByCode.Values.ToList(), ct);
            var inPlaceByCode = await LoadInPlaceRevisionSummariesAsync(repCodes, ct);

            var familyMembers = await db.PurchasePlans.AsNoTracking()
                .Where(p =>
                    (p.RootPlanCode != null && pagedRootKeys.Contains(p.RootPlanCode)) ||
                    pagedRootKeys.Contains(p.Code))
                .Select(p => new
                {
                    p.Code,
                    RootKey = p.RootPlanCode ?? p.Code,
                    p.Kind,
                    p.RevisionNumber,
                    p.Status,
                    p.CreatedAt,
                })
                .ToListAsync(ct);

            var familyByRootKey = familyMembers
                .GroupBy(m => m.RootKey)
                .ToDictionary(g => g.Key, g => g.ToList());

            var groupedDtos = new List<PurchasePlanDto>(pagedReps.Count);
            foreach (var rep in pagedReps)
            {
                if (!plansByCode.TryGetValue(rep.Code, out var plan)) continue;

                var sameKindFamily = familyByRootKey.TryGetValue(rep.RootKey, out var members)
                    ? members.Where(m => m.Kind == rep.Kind).ToList()
                    : [];

                var hasInPlace = inPlaceByCode.TryGetValue(plan.Code, out var inPlace);
                var revisionCount = Math.Max(Math.Max(1, sameKindFamily.Count), hasInPlace ? inPlace!.Count : 0);
                var pendingRev = sameKindFamily
                    .Where(m => m.Code != rep.Code &&
                        (m.RevisionNumber > rep.RevisionNumber ||
                         m.Status == PurchasePlanStatuses.Draft ||
                         m.Status == PurchasePlanStatuses.PendingL1 ||
                         m.Status == PurchasePlanStatuses.PendingL2))
                    .OrderByDescending(m => m.RevisionNumber)
                    .ThenByDescending(m => m.CreatedAt)
                    .FirstOrDefault();

                var hasActiveInPlace = hasInPlace && inPlace!.PendingRevisionId.HasValue;
                var paid = groupedPaidByPlan.TryGetValue(plan.Code, out var pAmt) ? pAmt : 0m;
                groupedDtos.Add(PurchasingMapper.ToPlanDto(plan, paid, groupedUsedPlans.Contains(plan.Code)) with
                {
                    RevisionCount = revisionCount,
                    PendingRevisionCode = hasActiveInPlace ? plan.Code : pendingRev?.Code,
                    PendingRevisionStatus = hasActiveInPlace ? inPlace!.PendingRevisionStatus : pendingRev?.Status,
                    PendingRevisionId = hasActiveInPlace ? inPlace!.PendingRevisionId : null,
                    PendingRevisionNumber = hasActiveInPlace ? inPlace!.PendingRevisionNumber : null,
                });
            }

            return new PurchasePlanPagedResponse(groupedDtos, groupedTotal, page, pageSize, groupedTotalPages);
        }

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(p => p.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var paidByPlan = await LoadPaidTotalsByPlanCodesAsync(items.Select(p => p.Code), ct);
        var usedPlans = await LoadUsedPlanCodesAsync(items, ct);
        var pagedInPlaceByCode = await LoadInPlaceRevisionSummariesAsync(items.Select(p => p.Code), ct);

        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        return new PurchasePlanPagedResponse(
            items.Select(p =>
            {
                var dto = PurchasingMapper.ToPlanDto(
                    p,
                    paidByPlan.TryGetValue(p.Code, out var paid) ? paid : 0m,
                    usedPlans.Contains(p.Code));
                if (!pagedInPlaceByCode.TryGetValue(p.Code, out var inPlace))
                    return dto;

                return dto with
                {
                    RevisionCount = Math.Max(1, inPlace.Count),
                    PendingRevisionCode = inPlace.PendingRevisionId.HasValue ? p.Code : dto.PendingRevisionCode,
                    PendingRevisionStatus = inPlace.PendingRevisionStatus ?? dto.PendingRevisionStatus,
                    PendingRevisionId = inPlace.PendingRevisionId,
                    PendingRevisionNumber = inPlace.PendingRevisionNumber,
                };
            }).ToList(),
            total, page, pageSize, totalPages);
    }

    private sealed record InPlaceRevisionSummary(
        int Count,
        int? PendingRevisionId,
        int? PendingRevisionNumber,
        string? PendingRevisionStatus);

    private async Task<Dictionary<string, InPlaceRevisionSummary>> LoadInPlaceRevisionSummariesAsync(
        IEnumerable<string> planCodes,
        CancellationToken ct)
    {
        var codes = planCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct()
            .ToList();
        if (codes.Count == 0) return [];

        var rows = await db.PurchasePlanRevisions.AsNoTracking()
            .Where(r => codes.Contains(r.PlanCode))
            .Select(r => new { r.Id, r.PlanCode, r.RevisionNumber, r.Status })
            .ToListAsync(ct);

        return rows
            .GroupBy(r => r.PlanCode)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var ordered = g.OrderByDescending(r => r.RevisionNumber).ToList();
                    var activePending = ordered.FirstOrDefault(r =>
                        r.Status is PurchasePlanRevisionStatuses.Draft
                            or PurchasePlanRevisionStatuses.PendingL1
                            or PurchasePlanRevisionStatuses.PendingL2);
                    if (activePending is null)
                    {
                        var latest = ordered.FirstOrDefault();
                        if (latest is not null && string.Equals(latest.Status, PurchasePlanRevisionStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
                            activePending = latest;
                    }

                    return new InPlaceRevisionSummary(
                        ordered.Count,
                        activePending?.Id,
                        activePending?.RevisionNumber,
                        activePending?.Status);
                });
    }

    public async Task<PurchasePlanDetailDto?> GetByCodeAsync(string code, CancellationToken ct = default)
    {
        var plan = await LoadDetailAsync(code, ct);
        if (plan is null) return null;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.view", "purchasing.factory.view");

        if (IsOpenRevision(plan))
        {
            var sourceIds = plan.Lines
                .Where(l => l.SourcePlanLineId.HasValue)
                .Select(l => l.SourcePlanLineId!.Value)
                .ToList();
            if (sourceIds.Count > 0)
            {
                var sourceLinesById = await LoadSourceLinesByIdAsync(sourceIds, ct);
                foreach (var line in plan.Lines)
                {
                    if (line.SourcePlanLineId is int sid && sourceLinesById.TryGetValue(sid, out var srcLine))
                        ApplyLiveExecution(line, srcLine);
                }
            }
        }

        var paid = await SumPaidTotalForPlanAsync(code, ct);
        var pendingByLineId = await LoadPendingOrderedByLineIdAsync(plan.Lines.Select(l => l.Id), ct);

        var relatedOrders = await db.PurchaseOrders.AsNoTracking()
            .Where(o => o.PlanCode == code)
            .OrderByDescending(o => o.CreatedAt)
            .Select(o => new PurchasePlanRelatedPoDto(
                o.Code,
                o.SupplierNameSnapshot ?? (o.Supplier != null ? o.Supplier.SupplierName : null),
                o.TotalAmount,
                o.ApprovalStatus,
                o.OrderPlacementStatus,
                o.DeliveryStatus,
                o.PaymentStatus,
                o.Items.Count,
                o.CreatedAt))
            .ToListAsync(ct);

        var lineIds = plan.Lines.Select(l => l.Id).Distinct().ToList();
        var poItems = await db.PurchaseOrderItems.AsNoTracking()
            .Where(i => i.PlanLineId.HasValue && lineIds.Contains(i.PlanLineId.Value))
            .Select(i => new
            {
                PlanLineId = i.PlanLineId!.Value,
                i.PoCode,
                i.Ordered,
                i.Received
            })
            .ToListAsync(ct);

        var posByLineId = poItems
            .GroupBy(i => i.PlanLineId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => new PurchasePlanLinePoDto(x.PoCode, x.Ordered, x.Received)).ToList());

        var rootCode = plan.RootPlanCode ?? plan.Code;
        var revisions = await db.PurchasePlans.AsNoTracking()
            .Where(p => p.Code == rootCode || p.RootPlanCode == rootCode)
            .OrderBy(p => p.RevisionNumber)
            .ThenBy(p => p.CreatedAt)
            .Select(p => new PurchasePlanRevisionSummaryDto(
                p.Code,
                p.RevisionNumber,
                p.Status,
                p.IsLatestRevision,
                p.CreatedAt,
                p.CreatedByName,
                p.PurchaseTotal,
                p.SupersedesPlanCode,
                p.SupersededByPlanCode,
                p.RejectReason))
            .ToListAsync(ct);

        var isUsed = relatedOrders.Count > 0
            || plan.Lines.Any(l => l.OrderedQty > 0 || l.ReceivedQty > 0 || l.DefectQty > 0 || l.FactoryIssuedQty > 0 || l.GeneralIssuedQty > 0)
            || !string.IsNullOrWhiteSpace(plan.SupersededByPlanCode)
            || !string.IsNullOrWhiteSpace(plan.RemadeToCode)
            || await db.WarehouseTransactions.AsNoTracking().AnyAsync(t => t.PurchasePlanCode == code, ct)
            || await db.PurchasePlans.AsNoTracking().AnyAsync(p => p.SupersedesPlanCode == code || p.RemadeFromCode == code, ct);

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);

        return PurchasingMapper.ToPlanDetailDto(plan, paid, pendingByLineId, posByLineId, relatedOrders, isUsed, sortPlan) with
        {
            Revisions = revisions,
        };
    }

    public async Task<PurchasePlanDetailDto> CreateAsync(CreatePurchasePlanRequest request, CancellationToken ct = default)
    {
        await createValidator.ValidateAndThrowAsync(request, ct);

        if (!string.IsNullOrWhiteSpace(request.TargetScope) && !PurchaseTargetScopes.IsValid(request.TargetScope))
            throw new PurchasingConflictException($"Phạm vi kế hoạch không hợp lệ: {request.TargetScope}.");

        var targetScope = PurchaseTargetScopes.Normalize(request.TargetScope);
        if (IsFactoryOnlyCaller("purchasing.plans.create", "purchasing.factory.create")
            && !string.Equals(targetScope, PurchaseTargetScopes.Factory, StringComparison.OrdinalIgnoreCase))
        {
            throw new ForbiddenException("Bạn chỉ có quyền tạo đề nghị mua hàng Nhà máy.");
        }
        string? projectCode = null;
        string? targetWarehouseId = null;

        if (targetScope == PurchaseTargetScopes.Factory)
        {
            targetWarehouseId = await Inventory.GetFactoryWarehouseIdAsync(ct);
            await Inventory.EnsureFactoryWarehouseAsync(targetWarehouseId, ct);
        }
        else
        {
            projectCode = string.IsNullOrWhiteSpace(request.ProjectCode)
                ? throw new PurchasingConflictException("ProjectCode là bắt buộc.")
                : request.ProjectCode.Trim();

            var projectExists = await db.Projects.AnyAsync(p => p.ProjectCode == projectCode, ct);
            if (!projectExists)
                throw new KeyNotFoundException($"Không tìm thấy dự án {projectCode}.");
        }

        var kind = string.IsNullOrWhiteSpace(request.Kind)
            ? PurchasePlanKinds.Plan
            : request.Kind.Trim();
        if (!PurchasePlanKinds.IsValid(kind))
            throw new PurchasingConflictException($"Loại phiếu không hợp lệ: {kind}.");

        return await SequentialCodeHelper.ExecuteWithUniqueRetryAsync(async () =>
        {
            db.ChangeTracker.Clear();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await TicketCodeAllocator.AcquireNamedLockAsync(db, "pur_plan_code", ct);

            var code = await codeGenerator.NextAsync(kind, targetScope, ct);
            var now = DateTime.UtcNow;
            var plan = new PurchasePlan
            {
                Code = code,
                ProjectCode = projectCode,
                TargetScope = targetScope,
                TargetWarehouseId = targetWarehouseId,
                Kind = kind,
                Status = PurchasePlanStatuses.Draft,
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
                CreatedById = CreatedByResolver.ResolveId(currentUser),
                CreatedByName = CreatedByResolver.Resolve(currentUser),
                CreatedAt = now,
                UpdatedAt = now,
            };

            if (request.Lines is { Count: > 0 })
            {
                var allCodes = request.Lines
                    .Select(l => l.MaterialCode)
                    .Where(c => !string.IsNullOrWhiteSpace(c));
                var serviceItemsByCode = await LoadServiceExpenseItemsByCodesAsync(allCodes, ct);

                var materialCodes = request.Lines
                    .Where(l =>
                    {
                        var c = l.MaterialCode?.Trim();
                        if (!string.IsNullOrEmpty(c) && serviceItemsByCode.ContainsKey(c)) return false;
                        return (l.LineType ?? PurchasePlanLineTypes.Material) == PurchasePlanLineTypes.Material;
                    })
                    .Select(l => l.MaterialCode);
                var materialsByCode = await LoadMaterialsByCodesAsync(materialCodes, ct);
                var categoriesById = await LoadCategoriesByIdAsync(materialsByCode.Count > 0, ct);

                ValidateMissingMaterials(
                    request.Lines.Select((l, i) => (l.MaterialCode, l.LineType, i + 1)),
                    materialsByCode,
                    serviceItemsByCode);

                var lineNo = 0;
                foreach (var src in request.Lines)
                {
                    lineNo++;
                    var rawCode = src.MaterialCode?.Trim();
                    ServiceExpenseItem? serviceItem = null;
                    var isServiceItem = !string.IsNullOrEmpty(rawCode) && serviceItemsByCode.TryGetValue(rawCode, out serviceItem);
                    var lineType = isServiceItem
                        ? (serviceItem!.Type == "expense" ? PurchasePlanLineTypes.Expense : PurchasePlanLineTypes.Service)
                        : (PurchasePlanLineTypes.IsValid(src.LineType) ? src.LineType! : PurchasePlanLineTypes.Material);

                    Material? material = null;
                    if (lineType == PurchasePlanLineTypes.Material && !isServiceItem)
                    {
                        material = RequireMaterial(src.MaterialCode, materialsByCode, lineNo);
                    }
                    plan.Lines.Add(MapCreateLine(src, code, lineNo, material, lineType, serviceItem, categoriesById, applyCatalogFallback: true));
                }

                RecalcTotals(plan);
            }

            db.PurchasePlans.Add(plan);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Purchasing,
                ActivityActions.PlanCreated,
                $"Tạo kế hoạch mua hàng [{code}]",
                ActivityCategories.Plan,
                EntityType: "purchase_plan",
                EntityCode: code), ct);

            return await GetByCodeAsync(code, ct)
                ?? throw new DomainRuleException($"Không tải được KHMH {code} sau khi tạo.");
        }, ct: ct);
    }

    public async Task<PurchasePlanDetailDto?> UpdateAsync(
        string code, UpdatePurchasePlanRequest request, CancellationToken ct = default)
    {
        await updateValidator.ValidateAndThrowAsync(request, ct);

        var plan = request.Lines is not null
            ? await db.PurchasePlans
                .Include(p => p.Lines)
                    .ThenInclude(l => l.Quotes)
                .FirstOrDefaultAsync(p => p.Code == code, ct)
            : await db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == code, ct);
        if (plan is null) return null;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.update", "purchasing.factory.update");

        var isStatusOnly =
            request.Lines is null
            && request.Note is null
            && !string.IsNullOrWhiteSpace(request.Status);

        if (!isStatusOnly && !PurchasePlanStatuses.IsEditable(plan.Status))
            throw new PurchasingConflictException("Chỉ chỉnh sửa nội dung được khi phiếu ở trạng thái nháp.");

        if (request.Lines is not null)
        {
            if (!string.Equals(plan.Status, PurchasePlanStatuses.Draft, StringComparison.OrdinalIgnoreCase))
                throw new PurchasingConflictException("Chỉ thay thế dòng khi phiếu ở trạng thái nháp.");

            Dictionary<int, PurchasePlanLine>? existingBySourceId = null;
            Dictionary<int, PurchasePlanLine>? sourceLinesById = null;
            if (!string.IsNullOrWhiteSpace(plan.SupersedesPlanCode))
            {
                existingBySourceId = plan.Lines
                    .Where(l => l.SourcePlanLineId.HasValue)
                    .ToDictionary(l => l.SourcePlanLineId!.Value);

                sourceLinesById = await LoadSourceLinesByIdAsync(existingBySourceId.Keys, ct);

                var seenSourceIds = new HashSet<int>();
                foreach (var src in request.Lines)
                {
                    if (src.SourcePlanLineId is int sid && !seenSourceIds.Add(sid))
                        throw new PurchasingConflictException($"Trùng lặp SourcePlanLineId ({sid}) trong danh sách dòng.");
                }

                foreach (var (sourceLineId, existing) in existingBySourceId)
                {
                    var matched = request.Lines.FirstOrDefault(l => l.SourcePlanLineId == sourceLineId);
                    var liveLineResolved = sourceLinesById.TryGetValue(sourceLineId, out var liveLine)
                        ? liveLine
                        : existing;
                    var liveCommittedQty = liveLineResolved.OrderedQty + liveLineResolved.FactoryIssuedQty + liveLineResolved.GeneralIssuedQty;
                    if (liveCommittedQty > 0)
                    {
                        if (matched is null)
                            throw new PurchasingConflictException(
                                $"Dòng '{existing.ProductName}' đã đặt mua hoặc cấp kho ({liveCommittedQty:G29} {existing.Unit}), không thể xóa khỏi phiên bản điều chỉnh.");
                        if (matched.Quantity < liveCommittedQty)
                            throw new PurchasingConflictException(
                                $"Dòng '{existing.ProductName}' đã đặt mua hoặc cấp kho {liveCommittedQty:G29} {existing.Unit}, số lượng mới ({matched.Quantity:G29}) không được nhỏ hơn số lượng đã sử dụng.");
                    }
                }
            }

            db.PurchasePlanLines.RemoveRange(plan.Lines);
            plan.Lines.Clear();

            var allCodes = request.Lines
                .Select(l => l.MaterialCode)
                .Where(c => !string.IsNullOrWhiteSpace(c));
            var serviceItemsByCode = await LoadServiceExpenseItemsByCodesAsync(allCodes, ct);

            var materialCodes = request.Lines
                .Where(l =>
                {
                    var c = l.MaterialCode?.Trim();
                    if (!string.IsNullOrEmpty(c) && serviceItemsByCode.ContainsKey(c)) return false;
                    return (l.LineType ?? PurchasePlanLineTypes.Material) == PurchasePlanLineTypes.Material;
                })
                .Select(l => l.MaterialCode);
            var materialsByCode = await LoadMaterialsByCodesAsync(materialCodes, ct);

            ValidateMissingMaterials(
                request.Lines.Select((l, i) => (l.MaterialCode, l.LineType, i + 1)),
                materialsByCode,
                serviceItemsByCode);

            var lineNo = 0;
            foreach (var src in request.Lines)
            {
                lineNo++;
                var rawCode = src.MaterialCode?.Trim();
                ServiceExpenseItem? serviceItem = null;
                var isServiceItem = !string.IsNullOrEmpty(rawCode) && serviceItemsByCode.TryGetValue(rawCode, out serviceItem);
                var lineType = isServiceItem
                    ? (serviceItem!.Type == "expense" ? PurchasePlanLineTypes.Expense : PurchasePlanLineTypes.Service)
                    : (PurchasePlanLineTypes.IsValid(src.LineType) ? src.LineType! : PurchasePlanLineTypes.Material);

                Material? material = null;
                if (lineType == PurchasePlanLineTypes.Material && !isServiceItem)
                {
                    material = RequireMaterial(src.MaterialCode, materialsByCode, lineNo);
                }
                var newLine = MapCreateLine(src, code, lineNo, material, lineType, serviceItem, applyCatalogFallback: false);
                if (existingBySourceId != null
                    && src.SourcePlanLineId is int sourceId
                    && existingBySourceId.TryGetValue(sourceId, out var prevLine))
                {
                    newLine.SourcePlanLineId = prevLine.SourcePlanLineId;
                    if (sourceLinesById != null && sourceLinesById.TryGetValue(sourceId, out var liveLine))
                        ApplyLiveExecution(newLine, liveLine);
                    else
                        ApplyLiveExecution(newLine, prevLine);
                }
                plan.Lines.Add(newLine);
            }

            RecalcTotals(plan);
        }

        if (request.Note is not null)
        {
            if (!PurchasePlanStatuses.IsEditable(plan.Status))
                throw new PurchasingConflictException("Chỉ sửa ghi chú khi phiếu ở trạng thái nháp.");
            plan.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            var status = request.Status.Trim();
            // Chỉ cho đóng / mở lại từ approved ↔ closed qua update status.
            if (string.Equals(status, PurchasePlanStatuses.Closed, StringComparison.OrdinalIgnoreCase))
            {
                if (!PurchasePlanStatuses.CanClose(plan.Status)
                    && !string.Equals(plan.Status, PurchasePlanStatuses.Closed, StringComparison.OrdinalIgnoreCase))
                    throw new PurchasingConflictException("Chỉ đóng được phiếu đã duyệt.");
                plan.Status = PurchasePlanStatuses.Closed;
            }
            else if (string.Equals(status, PurchasePlanStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(plan.Status, PurchasePlanStatuses.Closed, StringComparison.OrdinalIgnoreCase))
                    throw new PurchasingConflictException("Chỉ mở lại từ trạng thái đã đóng.");
                plan.Status = PurchasePlanStatuses.Approved;
            }
            else
            {
                throw new PurchasingConflictException(
                    "Không đổi trạng thái duyệt qua API sửa. Dùng gửi duyệt / duyệt cấp 1 / cấp 2 / từ chối / lập phiếu mới.");
            }
        }

        plan.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Cập nhật kế hoạch mua hàng [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<bool> DeleteAsync(string code, CancellationToken ct = default)
    {
        var plan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == code, ct);
        if (plan is null) return false;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.update", "purchasing.factory.update");

        var isAdmin = AdminRoleCheck.IsAdmin(currentUser, null);
        if (!isAdmin && !string.Equals(plan.Status, PurchasePlanStatuses.Draft, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ xóa được kế hoạch ở trạng thái nháp.");

        var hasOrders = await db.PurchaseOrders.AnyAsync(o => o.PlanCode == code, ct);
        if (hasOrders)
            throw new PurchasingConflictException("Không thể xóa kế hoạch đã có đơn mua hàng.");

        if (plan.Lines.Any(l => l.OrderedQty > 0 || l.ReceivedQty > 0 || l.DefectQty > 0 || l.FactoryIssuedQty > 0 || l.GeneralIssuedQty > 0))
            throw new PurchasingConflictException("Không thể xóa kế hoạch đã phát sinh đặt hàng, nhận hàng hoặc cấp vật tư.");

        var hasWarehouseTx = await db.WarehouseTransactions.AnyAsync(t => t.PurchasePlanCode == code, ct);
        if (hasWarehouseTx)
            throw new PurchasingConflictException("Không thể xóa kế hoạch đã phát sinh phiếu kho.");

        if (!string.IsNullOrWhiteSpace(plan.SupersededByPlanCode)
            || await db.PurchasePlans.AnyAsync(p => p.SupersedesPlanCode == code, ct))
            throw new PurchasingConflictException("Không thể xóa kế hoạch đã có phiên bản điều chỉnh kế thừa.");

        if (!string.IsNullOrWhiteSpace(plan.RemadeToCode)
            || await db.PurchasePlans.AnyAsync(p => p.RemadeFromCode == code, ct))
            throw new PurchasingConflictException("Không thể xóa kế hoạch đã được lập lại thành phiếu mới.");

        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        var now = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(plan.SupersedesPlanCode))
        {
            var oldPlan = await db.PurchasePlans
                .FirstOrDefaultAsync(p => p.Code == plan.SupersedesPlanCode, ct);
            if (oldPlan is not null
                && string.Equals(oldPlan.SupersededByPlanCode, code, StringComparison.OrdinalIgnoreCase))
            {
                oldPlan.Status = PurchasePlanStatuses.Approved;
                oldPlan.IsLatestRevision = true;
                oldPlan.SupersededByPlanCode = null;
                oldPlan.UpdatedAt = now;
            }
        }

        if (!string.IsNullOrWhiteSpace(plan.RemadeFromCode))
        {
            var sourcePlan = await db.PurchasePlans
                .FirstOrDefaultAsync(p => p.Code == plan.RemadeFromCode, ct);
            if (sourcePlan is not null
                && string.Equals(sourcePlan.RemadeToCode, code, StringComparison.OrdinalIgnoreCase))
            {
                sourcePlan.RemadeToCode = null;
                sourcePlan.UpdatedAt = now;
            }
        }

        var linkedEstimates = await db.PurchaseEstimates
            .Where(e => e.ConvertedPlanCode == code)
            .ToListAsync(ct);
        foreach (var estimate in linkedEstimates)
        {
            estimate.ConvertedPlanCode = null;
            estimate.UpdatedAt = now;
        }

        plan.DeletedAt = now;
        plan.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);

        if (!AdminRoleCheck.IsAdmin(currentUser, null))
        {
            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Purchasing,
                ActivityActions.PlanDeleted,
                $"Xóa kế hoạch mua hàng [{code}]",
                ActivityCategories.Plan,
                EntityType: "purchase_plan",
                EntityCode: code), ct);
        }

        return true;
    }
}
