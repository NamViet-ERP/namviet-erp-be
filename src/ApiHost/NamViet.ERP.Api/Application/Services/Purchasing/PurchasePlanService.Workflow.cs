using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.SupplierEvaluation;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public sealed partial class PurchasePlanService
{
    public async Task<PurchasePlanDetailDto> ConfirmImportAsync(
        ConfirmPurchasePlanImportRequest request, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(request.TargetScope) && !PurchaseTargetScopes.IsValid(request.TargetScope))
            throw new PurchasingConflictException($"Phạm vi kế hoạch không hợp lệ: {request.TargetScope}.");

        var targetScope = PurchaseTargetScopes.Normalize(request.TargetScope);
        if (IsFactoryOnlyCaller("purchasing.plans.import", "purchasing.factory.create")
            && !string.Equals(targetScope, PurchaseTargetScopes.Factory, StringComparison.OrdinalIgnoreCase))
        {
            throw new ForbiddenException("Bạn chỉ có quyền nhập Excel đề nghị mua hàng Nhà máy.");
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

        var validLines = request.Lines?.Where(l => l.IsValid).ToList()
            ?? throw new PurchasingConflictException("Danh sách dòng import trống.");
        if (validLines.Count == 0)
            throw new PurchasingConflictException("Không có dòng hợp lệ để import.");

        var allCodes = validLines
            .Select(l => l.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c));
        var serviceItemsByCode = await LoadServiceExpenseItemsByCodesAsync(allCodes, ct);

        var materialCodes = validLines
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
            validLines.Select((l, i) => (l.MaterialCode, l.LineType, l.LineNo > 0 ? l.LineNo : i + 1)),
            materialsByCode,
            serviceItemsByCode);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var code = await codeGenerator.NextAsync(PurchasePlanKinds.Plan, targetScope, ct);
        var now = DateTime.UtcNow;
        var plan = new PurchasePlan
        {
            Code = code,
            ProjectCode = projectCode,
            TargetScope = targetScope,
            TargetWarehouseId = targetWarehouseId,
            Kind = PurchasePlanKinds.Plan,
            Status = PurchasePlanStatuses.Draft,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            CreatedById = CreatedByResolver.ResolveId(currentUser),
            CreatedByName = CreatedByResolver.Resolve(currentUser),
            CreatedAt = now,
            UpdatedAt = now,
        };

        var lineNo = 0;
        foreach (var src in validLines.OrderBy(l => l.LineNo))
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
            var line = MapImportLine(src, code, lineNo, material, lineType, serviceItem, categoriesById);
            plan.Lines.Add(line);
        }

        RecalcTotals(plan);
        db.PurchasePlans.Add(plan);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanCreated,
            $"Import Excel tạo kế hoạch mua hàng [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: code), ct);

        return (await GetByCodeAsync(code, ct))!;
    }

    public async Task<PurchasePlanDetailDto?> SubmitAsync(string code, CancellationToken ct = default)
    {
        var plan = await db.PurchasePlans.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Code == code, ct);
        if (plan is null) return null;
        EnsureCanAccessPlanScope(plan, "purchasing.plans.submit", "purchasing.factory.update");
        if (!string.Equals(plan.Status, PurchasePlanStatuses.Draft, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ gửi duyệt được phiếu nháp.");
        if (plan.Lines.Count == 0)
            throw new PurchasingConflictException("Phiếu chưa có dòng vật tư, không thể gửi duyệt.");

        var now = DateTime.UtcNow;
        plan.Status = PurchasePlanStatuses.PendingL1;
        plan.SubmittedAt = now;
        plan.RejectedById = null;
        plan.RejectedByName = null;
        plan.RejectedAt = null;
        plan.RejectReason = null;
        plan.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Gửi duyệt [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchasePlanDetailDto?> ApproveL1Async(string code, CancellationToken ct = default)
    {
        var plan = await db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == code, ct);
        if (plan is null) return null;
        if (!string.Equals(plan.Status, PurchasePlanStatuses.PendingL1, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Phiếu không đang chờ duyệt cấp 1.");

        var now = DateTime.UtcNow;
        plan.Status = PurchasePlanStatuses.PendingL2;
        plan.L1ApprovedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        plan.L1ApprovedByName = currentUser.IsAuthenticated ? currentUser.Name : null;
        plan.L1ApprovedAt = now;
        plan.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Duyệt cấp 1 [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchasePlanDetailDto?> ApproveL2Async(string code, CancellationToken ct = default)
    {
        var plan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == code, ct);
        if (plan is null) return null;
        if (!string.Equals(plan.Status, PurchasePlanStatuses.PendingL2, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Phiếu không đang chờ duyệt cấp 2.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var now = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(plan.SupersedesPlanCode))
            await ApplyRevisionSupersedeAndSyncAsync(plan, now, ct);

        plan.Status = PurchasePlanStatuses.Approved;
        plan.IsLatestRevision = true;
        plan.L2ApprovedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        plan.L2ApprovedByName = currentUser.IsAuthenticated ? currentUser.Name : null;
        plan.L2ApprovedAt = now;
        plan.UpdatedAt = now;

        await MaterialCeilingSync.ApplyFromPlanAsync(db, code, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Duyệt cấp 2 [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchasePlanDetailDto?> UnapproveAsync(string code, CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var plan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == code, ct);
        if (plan is null) return null;

        var canUnapprove =
            string.Equals(plan.Status, PurchasePlanStatuses.PendingL1, StringComparison.OrdinalIgnoreCase)
            || string.Equals(plan.Status, PurchasePlanStatuses.PendingL2, StringComparison.OrdinalIgnoreCase)
            || string.Equals(plan.Status, PurchasePlanStatuses.Approved, StringComparison.OrdinalIgnoreCase)
            || string.Equals(plan.Status, PurchasePlanStatuses.ActiveLegacy, StringComparison.OrdinalIgnoreCase);
        if (!canUnapprove)
            throw new PurchasingConflictException($"Chỉ hủy duyệt được KHMH đang chờ duyệt hoặc đã duyệt (trạng thái hiện tại: {plan.Status}).");

        if (!string.IsNullOrWhiteSpace(plan.SupersededByPlanCode))
            throw new PurchasingConflictException("Không thể hủy duyệt KHMH đã bị thay thế bởi phiên bản điều chỉnh mới hơn.");

        if (plan.Lines.Any(l => l.FactoryIssuedQty > 0 || l.GeneralIssuedQty > 0))
            throw new PurchasingConflictException("Không thể hủy duyệt KHMH đã có dòng cấp vật tư từ Kho vật tư phụ hoặc Kho tồn.");

        var hasActivePo = await db.PurchaseOrders.AsNoTracking()
            .AnyAsync(o => o.PlanCode == code && o.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled, ct);
        if (hasActivePo)
            throw new PurchasingConflictException("Không thể hủy duyệt KHMH đã có đơn mua hàng chưa hủy.");

        var now = DateTime.UtcNow;
        plan.Status = PurchasePlanStatuses.Draft;
        plan.SubmittedAt = null;
        plan.L1ApprovedById = null;
        plan.L1ApprovedByName = null;
        plan.L1ApprovedAt = null;
        plan.L2ApprovedById = null;
        plan.L2ApprovedByName = null;
        plan.L2ApprovedAt = null;
        plan.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Hủy duyệt [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    private async Task ApplyRevisionSupersedeAndSyncAsync(
        PurchasePlan revision,
        DateTime now,
        CancellationToken ct)
    {
        var oldPlan = await db.PurchasePlans
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Code == revision.SupersedesPlanCode, ct);
        if (oldPlan is null) return;

        var revLineBySourceId = revision.Lines
            .Where(l => l.SourcePlanLineId.HasValue)
            .ToDictionary(l => l.SourcePlanLineId!.Value);

        foreach (var oldLine in oldPlan.Lines)
        {
            revLineBySourceId.TryGetValue(oldLine.Id, out var revLine);
            var oldCommitted = oldLine.OrderedQty + oldLine.FactoryIssuedQty + oldLine.GeneralIssuedQty;
            if (oldCommitted > 0)
            {
                if (revLine is null)
                    throw new PurchasingConflictException(
                        $"Dòng '{oldLine.ProductName}' đã đặt mua hoặc cấp kho ({oldCommitted:G29} {oldLine.Unit}) trên bản đang chạy, không thể duyệt bản điều chỉnh đã xóa dòng này.");
                if (revLine.Quantity < oldCommitted)
                    throw new PurchasingConflictException(
                        $"Dòng '{oldLine.ProductName}' đã đặt mua hoặc cấp kho {oldCommitted:G29} {oldLine.Unit} trên bản đang chạy, số lượng điều chỉnh ({revLine.Quantity:G29}) không được nhỏ hơn số lượng đã sử dụng.");
            }

            if (revLine is not null)
                ApplyLiveExecution(revLine, oldLine);
        }

        oldPlan.Status = PurchasePlanStatuses.Superseded;
        oldPlan.IsLatestRevision = false;
        oldPlan.SupersededByPlanCode = revision.Code;
        oldPlan.UpdatedAt = now;

        await SyncEstimateOnRevisionApprovedAsync(oldPlan.Code, revision, now, ct);
        await SyncPurchaseOrdersOnRevisionApprovedAsync(oldPlan.Code, revision, now, ct);
    }

    private async Task SyncEstimateOnRevisionApprovedAsync(
        string oldPlanCode,
        PurchasePlan revision,
        DateTime now,
        CancellationToken ct)
    {
        var estimate = await db.PurchaseEstimates
            .FirstOrDefaultAsync(e => e.ConvertedPlanCode == oldPlanCode, ct);
        if (estimate is null) return;

        var prevVersion = await db.PurchaseEstimateVersions
            .Include(v => v.Lines)
            .FirstOrDefaultAsync(
                v => v.EstimateId == estimate.Id && v.VersionNumber == estimate.CurrentVersion, ct);

        var prevQtyByCode = prevVersion?.Lines
            .GroupBy(l => l.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().NewQty, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        var prevPriceByCode = prevVersion?.Lines
            .GroupBy(l => l.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().EstimateUnitPrice, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        var actorId = currentUser.IsAuthenticated ? currentUser.Id : Guid.Empty;
        var actorName = string.IsNullOrWhiteSpace(currentUser.Name)
            ? (string.IsNullOrWhiteSpace(currentUser.Email) ? "Hệ thống" : currentUser.Email)
            : currentUser.Name;

        var maxExistingVersion = await db.PurchaseEstimateVersions
            .IgnoreQueryFilters()
            .Where(v => v.EstimateId == estimate.Id)
            .MaxAsync(v => (int?)v.VersionNumber, ct) ?? 0;
        var nextVersionNo = Math.Max(estimate.CurrentVersion, maxExistingVersion) + 1;
        var clampedActorName = actorName.Length <= 200 ? actorName : actorName[..200];
        var newVersion = new PurchaseEstimateVersion
        {
            EstimateId = estimate.Id,
            VersionNumber = nextVersionNo,
            UpdatedById = actorId,
            UpdatedByName = clampedActorName,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.PurchaseEstimateVersions.Add(newVersion);

        var materialLines = revision.Lines
            .Where(l => string.Equals(l.LineType ?? PurchasePlanLineTypes.Material, PurchasePlanLineTypes.Material, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(l.MaterialCode))
            .OrderBy(l => l.LineNo)
            .GroupBy(l => l.MaterialCode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var matCodes = materialLines.Select(g => g.Key).ToList();
        var materialsByCode = matCodes.Count == 0
            ? new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase)
            : (await db.Materials.AsNoTracking()
                .Where(m => matCodes.Contains(m.MaterialCode))
                .ToListAsync(ct))
                .Where(m => !string.IsNullOrWhiteSpace(m.MaterialCode))
                .GroupBy(m => m.MaterialCode.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var cats = matCodes.Count == 0
            ? new Dictionary<int, MaterialCategory>()
            : await db.MaterialCategories.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);

        static string? ClampStr(string? val, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(val)) return null;
            var t = val.Trim();
            return t.Length <= maxLen ? t : t[..maxLen];
        }

        foreach (var grp in materialLines)
        {
            var matCode = grp.Key;
            var first = grp.First();
            materialsByCode.TryGetValue(matCode, out var mat);

            string? categoryName = first.Category;
            if (mat is not null && cats.TryGetValue(mat.CategoryId, out var leaf))
            {
                var path = MaterialCategoryHelper.BuildPath(leaf, cats);
                categoryName = path.NhomVatTu ?? path.DanhMuc ?? leaf.Name;
            }

            prevQtyByCode.TryGetValue(matCode, out var oldQty);
            prevPriceByCode.TryGetValue(matCode, out var prevPrice);
            var estPrice = Math.Round(first.BudgetUnitPrice ?? first.ProposalUnitPrice ?? prevPrice, 2, MidpointRounding.AwayFromZero);

            db.PurchaseEstimateLines.Add(new PurchaseEstimateLine
            {
                VersionId = newVersion.Id,
                MaterialCode = ClampStr(matCode, 100) ?? matCode,
                MaterialName = ClampStr(mat?.MaterialName ?? first.ProductName, 255) ?? matCode,
                CategoryName = ClampStr(categoryName, 200),
                Unit = ClampStr(mat?.Unit ?? first.Unit, 50) ?? string.Empty,
                OldQty = oldQty,
                NewQty = grp.Sum(l => l.Quantity),
                EstimateUnitPrice = estPrice,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        estimate.CurrentVersion = nextVersionNo;
        estimate.ConvertedPlanCode = ClampStr(revision.Code, 30);
        estimate.UpdatedById = actorId;
        estimate.UpdatedByName = clampedActorName;
        estimate.UpdatedAt = now;
    }

    private async Task SyncPurchaseOrdersOnRevisionApprovedAsync(
        string oldPlanCode,
        PurchasePlan revision,
        DateTime now,
        CancellationToken ct)
    {
        var pos = await db.PurchaseOrders
            .Include(o => o.Items)
            .Where(o => o.PlanCode == oldPlanCode)
            .ToListAsync(ct);

        if (pos.Count == 0) return;

        var newLineBySourceId = revision.Lines
            .Where(l => l.SourcePlanLineId.HasValue)
            .ToDictionary(l => l.SourcePlanLineId!.Value);

        foreach (var po in pos)
        {
            po.PlanCode = revision.Code;
            po.UpdatedAt = now;

            var isDraftNotPlaced =
                string.Equals(po.ApprovalStatus, PurchaseOrderApprovalStatuses.Draft, StringComparison.OrdinalIgnoreCase)
                && string.Equals(po.OrderPlacementStatus, PurchaseOrderPlacementStatuses.NotPlaced, StringComparison.OrdinalIgnoreCase);

            if (!isDraftNotPlaced)
            {
                foreach (var item in po.Items)
                {
                    if (item.PlanLineId.HasValue && newLineBySourceId.TryGetValue(item.PlanLineId.Value, out var mapped))
                        item.PlanLineId = mapped.Id;
                }
                continue;
            }

            foreach (var item in po.Items.ToList())
            {
                if (!item.PlanLineId.HasValue) continue;

                if (!newLineBySourceId.TryGetValue(item.PlanLineId.Value, out var newLine)
                    || newLine.RemainingOrderableQty <= 0)
                {
                    po.Items.Remove(item);
                    db.PurchaseOrderItems.Remove(item);
                    continue;
                }

                item.PlanLineId = newLine.Id;
                item.Name = newLine.ProductName;
                item.Spec = newLine.Spec;
                item.Unit = newLine.Unit;
                item.KgPerUnit = PurchasingMapper.ResolvePlanLineKgPerUnit(newLine) ?? item.KgPerUnit;
                item.EstPrice = newLine.BudgetUnitPrice ?? newLine.ProposalUnitPrice ?? item.EstPrice;
                item.Ordered = Math.Min(item.Ordered, newLine.RemainingOrderableQty);
            }

            if (po.Items.Count == 0)
            {
                throw new PurchasingConflictException(
                    $"Đơn hàng nháp {po.Code} không còn dòng vật tư hợp lệ sau khi điều chỉnh KHMH. Vui lòng cập nhật hoặc xóa đơn hàng nháp {po.Code} trước khi duyệt.");
            }

            po.TotalAmount = Math.Round(po.Items.Sum(i => PurchasingMapper.ComputePoLineAmount(i.Ordered, i.PoPrice, i.KgPerUnit)), 2);
        }
    }

    public async Task<PurchasePlanDetailDto?> RejectAsync(
        string code, RejectPurchasePlanRequest request, CancellationToken ct = default)
    {
        var plan = await db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == code, ct);
        if (plan is null) return null;
        if (!string.Equals(plan.Status, PurchasePlanStatuses.PendingL1, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(plan.Status, PurchasePlanStatuses.PendingL2, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ từ chối được phiếu đang chờ duyệt.");

        var now = DateTime.UtcNow;
        plan.Status = PurchasePlanStatuses.Rejected;
        plan.RejectedById = currentUser.IsAuthenticated ? currentUser.Id : null;
        plan.RejectedByName = currentUser.IsAuthenticated ? currentUser.Name : null;
        plan.RejectedAt = now;
        plan.RejectReason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        plan.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanUpdated,
            $"Từ chối duyệt [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: code), ct);

        return await GetByCodeAsync(code, ct);
    }

    public async Task<PurchasePlanDetailDto> RemakeAsync(string code, CancellationToken ct = default)
    {
        var source = await db.PurchasePlans
            .Include(p => p.Lines)
                .ThenInclude(l => l.Quotes)
            .FirstOrDefaultAsync(p => p.Code == code, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy phiếu {code}.");
        EnsureCanAccessPlanScope(source, "purchasing.plans.remake", "purchasing.factory.update");

        if (!string.Equals(source.Status, PurchasePlanStatuses.Rejected, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ lập phiếu mới từ phiếu bị từ chối.");

        var newCode = await codeGenerator.NextAsync(source.Kind, source.TargetScope, ct);
        var now = DateTime.UtcNow;
        var clone = new PurchasePlan
        {
            Code = newCode,
            ProjectCode = source.ProjectCode,
            TargetScope = source.TargetScope,
            TargetWarehouseId = source.TargetWarehouseId,
            Kind = source.Kind,
            Status = PurchasePlanStatuses.Draft,
            Note = source.Note,
            RemadeFromCode = source.Code,
            CreatedById = CreatedByResolver.ResolveId(currentUser),
            CreatedByName = CreatedByResolver.Resolve(currentUser),
            CreatedAt = now,
            UpdatedAt = now,
            BudgetTotal = source.BudgetTotal,
            ProposalTotal = source.ProposalTotal,
            PurchaseTotal = source.PurchaseTotal,
            PaidTotal = 0,
        };

        foreach (var line in source.Lines.OrderBy(l => l.LineNo))
        {
            var clonedLine = CloneLine(line, newCode);
            clone.Lines.Add(clonedLine);
        }

        source.RemadeToCode = newCode;
        source.UpdatedAt = now;

        db.PurchasePlans.Add(clone);
        await db.SaveChangesAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanCreated,
            $"Lập phiếu mới [{newCode}] từ phiếu từ chối [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: newCode), ct);

        return (await GetByCodeAsync(newCode, ct))!;
    }

    public async Task<PurchasePlanDetailDto> ReviseAsync(string code, CancellationToken ct = default)
    {
        var newCode = await SequentialCodeHelper.ExecuteWithUniqueRetryAsync(async () =>
        {
            db.ChangeTracker.Clear();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await TicketCodeAllocator.AcquireNamedLockAsync(db, "pur_plan_code", ct);

            var source = await db.PurchasePlans
                .Include(p => p.Lines)
                    .ThenInclude(l => l.Quotes)
                .FirstOrDefaultAsync(p => p.Code == code, ct)
                ?? throw new KeyNotFoundException($"Không tìm thấy phiếu {code}.");
            EnsureCanAccessPlanScope(source, "purchasing.plans.update", "purchasing.factory.update");

            if (!PurchasePlanStatuses.CanCreatePurchaseOrder(source.Status) || !source.IsLatestRevision)
                throw new PurchasingConflictException(
                    "Chỉ tạo phiên bản điều chỉnh từ KHMH đã duyệt và là phiên bản mới nhất.");

            var rootCode = source.RootPlanCode ?? source.Code;
            var hasActiveRevision = await db.PurchasePlans.AnyAsync(p =>
                (p.RootPlanCode == rootCode || p.SupersedesPlanCode == source.Code)
                && (p.Status == PurchasePlanStatuses.Draft
                    || p.Status == PurchasePlanStatuses.PendingL1
                    || p.Status == PurchasePlanStatuses.PendingL2), ct);

            if (hasActiveRevision)
                throw new PurchasingConflictException(
                    $"Đã tồn tại phiên bản điều chỉnh đang xử lý cho KHMH [{rootCode}].");

            var generatedCode = await codeGenerator.NextAsync(source.Kind, source.TargetScope, ct);
            var now = DateTime.UtcNow;

            var revision = new PurchasePlan
            {
                Code = generatedCode,
                ProjectCode = source.ProjectCode,
                TargetScope = source.TargetScope,
                TargetWarehouseId = source.TargetWarehouseId,
                Kind = source.Kind,
                Status = PurchasePlanStatuses.Draft,
                Note = source.Note,
                RootPlanCode = rootCode,
                RevisionNumber = source.RevisionNumber + 1,
                SupersedesPlanCode = source.Code,
                IsLatestRevision = false,
                CreatedById = CreatedByResolver.ResolveId(currentUser),
                CreatedByName = CreatedByResolver.Resolve(currentUser),
                CreatedAt = now,
                UpdatedAt = now,
                BudgetTotal = source.BudgetTotal,
                ProposalTotal = source.ProposalTotal,
                PurchaseTotal = source.PurchaseTotal,
                PaidTotal = source.PaidTotal,
            };

            foreach (var line in source.Lines.OrderBy(l => l.LineNo))
                revision.Lines.Add(CloneLine(line, generatedCode, preserveExecution: true));

            db.PurchasePlans.Add(revision);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return (generatedCode, revision.RevisionNumber);
        }, ct: ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PlanCreated,
            $"Tạo phiên bản điều chỉnh [{newCode.generatedCode}] (lần {newCode.RevisionNumber}) từ [{code}]",
            ActivityCategories.Plan,
            EntityType: "purchase_plan",
            EntityCode: newCode.generatedCode), ct);

        return (await GetByCodeAsync(newCode.generatedCode, ct))!;
    }

    public void RecalcTotals(PurchasePlan plan)
    {
        plan.BudgetTotal = Math.Round(plan.Lines.Sum(l => l.BudgetAmount ?? 0m), 2);
        plan.ProposalTotal = Math.Round(plan.Lines.Sum(l => l.ProposalAmount ?? 0m), 2);
        plan.PurchaseTotal = Math.Round(plan.Lines.Sum(l =>
            l.SelectedAmount ?? l.PurchaseAmount ?? 0m), 2);
        // PaidTotal (= Tổng chi): tổng TotalAmount các PO thuộc KHMH đã thanh toán đủ (paymentStatus=paid).
        // Tính live khi List/Get; giữ giá trị hiện có khi chỉ recalc dòng.
        plan.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Tổng chi KHMH = tổng tiền các PO đã thanh toán (PaymentStatus = paid).
    /// </summary>
    public async Task SyncPaidTotalAsync(string planCode, CancellationToken ct = default)
    {
        var plan = await db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == planCode, ct);
        if (plan is null) return;
        plan.PaidTotal = await SumPaidTotalForPlanAsync(planCode, ct);
        plan.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<PurchasePlanVarianceDto>> GetVarianceAsync(
        string? planCode = null,
        string? projectCode = null,
        CancellationToken ct = default)
    {
        var q = db.PurchasePlans.AsNoTracking()
            .Include(p => p.Lines)
            .AsQueryable();

        if (IsFactoryOnlyCaller("purchasing.plans.view", "purchasing.factory.view"))
            q = q.Where(p => p.TargetScope == PurchaseTargetScopes.Factory);

        if (!string.IsNullOrWhiteSpace(planCode))
            q = q.Where(p => p.Code == planCode.Trim());
        if (!string.IsNullOrWhiteSpace(projectCode))
            q = q.Where(p => p.ProjectCode == projectCode.Trim());

        var plans = await q
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(ct);

        var today = VietnamClock.Today;
        var result = new List<PurchasePlanVarianceDto>(plans.Count);

        foreach (var plan in plans)
        {
            var lines = plan.Lines
                .OrderBy(l => l.LineNo)
                .Select(l => ToVarianceLine(plan, l, today))
                .ToList();

            result.Add(new PurchasePlanVarianceDto(plan.Code, plan.ProjectCode, lines));
        }

        return result;
    }
}
