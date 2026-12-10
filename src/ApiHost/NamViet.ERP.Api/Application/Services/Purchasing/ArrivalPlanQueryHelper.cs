using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

internal sealed record ArrivalPlanCandidateRow(
    int LineId,
    string PlanCode,
    string? RawProjectCode,
    string ProjectCode,
    string ProjectName,
    string? MaterialCode,
    string ProductName,
    string Unit,
    decimal Quantity,
    decimal OrderedQty,
    decimal ReceivedQty,
    decimal RemainingQty,
    DateOnly? ExpectedDeliveryDate,
    string? PurchaseSupplierName,
    decimal? UnitPrice,
    string? PoCode,
    string? PendingReceiptCode,
    string SourceType,
    DateTime SortAt);

internal static class ArrivalPlanQueryHelper
{
    public static async Task<IReadOnlyList<ArrivalPlanCandidateRow>> LoadOpenArrivalLinesAsync(
        WarehouseDbContext db,
        string? projectCodeFilter = null,
        IReadOnlySet<string>? scopedProjectCodes = null,
        CancellationToken ct = default)
    {
        // 1. Nguồn A: Phiếu nhập kho "Nhập dự kiến" (Pending, không phải xuất thẳng)
        var pendingImports = await db.WarehouseTransactions
            .AsNoTracking()
            .Include(t => t.Project)
            .Include(t => t.Supplier)
            .Include(t => t.Items)
            .ThenInclude(i => i.Material)
            .Where(t => t.TransactionType == TransactionType.Import
                        && t.ApprovalStatus == ApprovalStatus.Pending
                        && !t.IsDirectProcurement)
            .ToListAsync(ct);

        var refPoCodes = pendingImports
            .Select(t => t.ReferenceCode?.Trim())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var importPlanLineIds = pendingImports
            .SelectMany(t => t.Items)
            .Where(i => i.PurchasePlanLineId.HasValue)
            .Select(i => i.PurchasePlanLineId!.Value)
            .Distinct()
            .ToList();

        // 2. Nguồn B: Đơn hàng (PO) đã gửi/duyệt/đặt (không phải Draft, Rejected, Cancelled) + PO được tham chiếu từ NK dự kiến
        var orders = await db.PurchaseOrders
            .AsNoTracking()
            .Include(o => o.Project)
            .Include(o => o.Supplier)
            .Include(o => o.Items)
            .ThenInclude(i => i.PlanLine)
            .Where(o => (o.ApprovalStatus != PurchaseOrderApprovalStatuses.Draft
                         && o.ApprovalStatus != PurchaseOrderApprovalStatuses.Rejected
                         && o.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled)
                        || refPoCodes.Contains(o.Code))
            .ToListAsync(ct);

        var poByCode = new Dictionary<string, PurchaseOrder>(StringComparer.OrdinalIgnoreCase);
        var poItemById = new Dictionary<int, (PurchaseOrder Po, PurchaseOrderItem Item)>();
        foreach (var po in orders)
        {
            poByCode.TryAdd(po.Code, po);
            foreach (var item in po.Items)
            {
                poItemById.TryAdd(item.Id, (po, item));
            }
        }

        var planLineLookup = importPlanLineIds.Count > 0
            ? await db.PurchasePlanLines
                .AsNoTracking()
                .Where(l => importPlanLineIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, ct)
            : new Dictionary<int, PurchasePlanLine>();

        var rows = new List<ArrivalPlanCandidateRow>();
        var coveredPoItemIds = new HashSet<int>();
        var coveredPlanLineIds = new HashSet<int>();

        // Gộp Nguồn A (NK dự kiến) và liên kết PO item nếu có
        foreach (var t in pendingImports)
        {
            var tRawProjectCode = t.BeneficiaryProjectCode ?? t.ProjectCode;
            var tRefCode = string.IsNullOrWhiteSpace(t.ReferenceCode) ? null : t.ReferenceCode.Trim();
            PurchaseOrder? refPo = null;
            if (tRefCode is not null)
                poByCode.TryGetValue(tRefCode, out refPo);

            foreach (var item in t.Items)
            {
                if (item.Quantity <= 0)
                    continue;

                (PurchaseOrder Po, PurchaseOrderItem Item)? matchedPo = null;
                if (TryParsePoItemId(item.Notes, out var parsedPoItemId)
                    && poItemById.TryGetValue(parsedPoItemId, out var byId))
                {
                    matchedPo = byId;
                }
                else if (refPo is not null)
                {
                    var byMaterial = refPo.Items.FirstOrDefault(pi =>
                        (!string.IsNullOrWhiteSpace(item.MaterialCode)
                         && !string.IsNullOrWhiteSpace(pi.MaterialCode)
                         && string.Equals(pi.MaterialCode, item.MaterialCode, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(item.MaterialNameSnapshot)
                            && string.Equals(pi.Name, item.MaterialNameSnapshot, StringComparison.OrdinalIgnoreCase)));
                    if (byMaterial is not null)
                        matchedPo = (refPo, byMaterial);
                }

                if (matchedPo is not null)
                {
                    var (po, poItem) = matchedPo.Value;
                    coveredPoItemIds.Add(poItem.Id);
                    if (poItem.PlanLineId.HasValue)
                        coveredPlanLineIds.Add(poItem.PlanLineId.Value);

                    var rawProjectCode = tRawProjectCode ?? po.ProjectCode;
                    var projectCode = rawProjectCode ?? "KHO-NHA-MAY";
                    var projectName = t.Project?.ProjectName
                                      ?? po.Project?.ProjectName
                                      ?? (rawProjectCode ?? "Kho Nhà máy (Vật tư phụ)");
                    var expectedDate = poItem.ExpectedDeliveryDate ?? poItem.PlanLine?.ExpectedDeliveryDate;

                    rows.Add(new ArrivalPlanCandidateRow(
                        LineId: poItem.PlanLineId ?? poItem.Id,
                        PlanCode: !string.IsNullOrWhiteSpace(po.PlanCode) ? po.PlanCode : (t.PurchasePlanCode ?? string.Empty),
                        RawProjectCode: rawProjectCode,
                        ProjectCode: projectCode,
                        ProjectName: projectName,
                        MaterialCode: !string.IsNullOrWhiteSpace(item.MaterialCode) ? item.MaterialCode : poItem.MaterialCode,
                        ProductName: item.MaterialNameSnapshot ?? poItem.Name,
                        Unit: item.UnitSnapshot ?? poItem.Unit,
                        Quantity: poItem.Ordered,
                        OrderedQty: poItem.Ordered,
                        ReceivedQty: poItem.Received,
                        RemainingQty: item.Quantity,
                        ExpectedDeliveryDate: expectedDate,
                        PurchaseSupplierName: t.SupplierName ?? po.SupplierNameSnapshot ?? po.Supplier?.SupplierName,
                        UnitPrice: item.UnitPrice > 0 ? item.UnitPrice : (poItem.PoPrice > 0 ? poItem.PoPrice : poItem.EstPrice),
                        PoCode: po.Code,
                        PendingReceiptCode: t.TicketCode,
                        SourceType: "pending_receipt",
                        SortAt: t.CreatedAt));
                }
                else
                {
                    DateOnly? expectedDate = null;
                    if (item.PurchasePlanLineId.HasValue)
                    {
                        coveredPlanLineIds.Add(item.PurchasePlanLineId.Value);
                        if (planLineLookup.TryGetValue(item.PurchasePlanLineId.Value, out var linkedPlanLine))
                            expectedDate = linkedPlanLine.ExpectedDeliveryDate;
                    }

                    var projectCode = tRawProjectCode ?? "KHO-NHA-MAY";
                    var projectName = t.Project?.ProjectName ?? (tRawProjectCode ?? "Kho Nhà máy (Vật tư phụ)");

                    rows.Add(new ArrivalPlanCandidateRow(
                        LineId: item.Id,
                        PlanCode: t.PurchasePlanCode ?? string.Empty,
                        RawProjectCode: tRawProjectCode,
                        ProjectCode: projectCode,
                        ProjectName: projectName,
                        MaterialCode: item.MaterialCode,
                        ProductName: item.MaterialNameSnapshot ?? item.Material?.MaterialName ?? item.MaterialCode,
                        Unit: item.UnitSnapshot ?? item.Material?.Unit ?? string.Empty,
                        Quantity: item.PlannedQuantity > 0 ? item.PlannedQuantity : item.Quantity,
                        OrderedQty: 0m,
                        ReceivedQty: 0m,
                        RemainingQty: item.Quantity,
                        ExpectedDeliveryDate: expectedDate,
                        PurchaseSupplierName: t.SupplierName ?? t.Supplier?.SupplierName,
                        UnitPrice: item.UnitPrice,
                        PoCode: tRefCode,
                        PendingReceiptCode: t.TicketCode,
                        SourceType: "pending_receipt",
                        SortAt: t.CreatedAt));
                }
            }
        }

        // Gộp Nguồn B (PO items còn SL chờ nhận chưa được cover bởi NK dự kiến)
        foreach (var po in orders)
        {
            if (po.ApprovalStatus == PurchaseOrderApprovalStatuses.Draft
                || po.ApprovalStatus == PurchaseOrderApprovalStatuses.Rejected
                || po.ApprovalStatus == PurchaseOrderApprovalStatuses.Cancelled)
            {
                continue;
            }

            foreach (var poItem in po.Items)
            {
                var remaining = poItem.Ordered - poItem.Received - poItem.Defected;
                if (remaining <= 0)
                    continue;

                if (poItem.PlanLineId.HasValue)
                    coveredPlanLineIds.Add(poItem.PlanLineId.Value);

                if (coveredPoItemIds.Contains(poItem.Id))
                    continue;

                var rawProjectCode = po.ProjectCode;
                var projectCode = rawProjectCode ?? "KHO-NHA-MAY";
                var projectName = po.Project?.ProjectName ?? (rawProjectCode ?? "Kho Nhà máy (Vật tư phụ)");
                var expectedDate = poItem.ExpectedDeliveryDate ?? poItem.PlanLine?.ExpectedDeliveryDate;

                rows.Add(new ArrivalPlanCandidateRow(
                    LineId: poItem.PlanLineId ?? poItem.Id,
                    PlanCode: po.PlanCode,
                    RawProjectCode: rawProjectCode,
                    ProjectCode: projectCode,
                    ProjectName: projectName,
                    MaterialCode: poItem.MaterialCode,
                    ProductName: poItem.Name,
                    Unit: poItem.Unit,
                    Quantity: poItem.Ordered,
                    OrderedQty: poItem.Ordered,
                    ReceivedQty: poItem.Received,
                    RemainingQty: remaining,
                    ExpectedDeliveryDate: expectedDate,
                    PurchaseSupplierName: po.SupplierNameSnapshot ?? po.Supplier?.SupplierName,
                    UnitPrice: poItem.PoPrice > 0 ? poItem.PoPrice : poItem.EstPrice,
                    PoCode: po.Code,
                    PendingReceiptCode: null,
                    SourceType: "po",
                    SortAt: po.UpdatedAt));
            }
        }

        // Gộp Nguồn C (Dòng KHMH đã duyệt có ExpectedDeliveryDate != null, chưa được cover bởi PO/NK)
        var planLines = await db.PurchasePlanLines
            .AsNoTracking()
            .Include(l => l.Plan)
            .ThenInclude(p => p!.Project)
            .Where(l => l.Plan != null
                        && (l.Plan.Status == PurchasePlanStatuses.Approved
                            || l.Plan.Status == PurchasePlanStatuses.ActiveLegacy))
            .Where(l => l.ExpectedDeliveryDate != null)
            .Where(l => l.Quantity - l.ReceivedQty > 0)
            .ToListAsync(ct);

        foreach (var l in planLines)
        {
            if (coveredPlanLineIds.Contains(l.Id))
                continue;

            var rawProjectCode = l.Plan!.ProjectCode;
            var projectCode = rawProjectCode ?? "KHO-NHA-MAY";
            var projectName = l.Plan.Project?.ProjectName ?? (rawProjectCode ?? "Kho Nhà máy (Vật tư phụ)");

            rows.Add(new ArrivalPlanCandidateRow(
                LineId: l.Id,
                PlanCode: l.PlanCode,
                RawProjectCode: rawProjectCode,
                ProjectCode: projectCode,
                ProjectName: projectName,
                MaterialCode: l.MaterialCode,
                ProductName: l.ProductName,
                Unit: l.Unit,
                Quantity: l.Quantity,
                OrderedQty: l.OrderedQty,
                ReceivedQty: l.ReceivedQty,
                RemainingQty: Math.Max(0m, l.Quantity - l.ReceivedQty),
                ExpectedDeliveryDate: l.ExpectedDeliveryDate,
                PurchaseSupplierName: l.PurchaseSupplierName,
                UnitPrice: l.PurchaseUnitPrice ?? l.SelectedUnitPrice,
                PoCode: null,
                PendingReceiptCode: null,
                SourceType: "plan",
                SortAt: l.Plan.UpdatedAt));
        }

        // Lọc theo projectCode và scopedProjectCodes
        IEnumerable<ArrivalPlanCandidateRow> filtered = rows;
        if (!string.IsNullOrWhiteSpace(projectCodeFilter))
        {
            var trimmed = projectCodeFilter.Trim();
            filtered = filtered.Where(r =>
                string.Equals(r.RawProjectCode, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.ProjectCode, trimmed, StringComparison.OrdinalIgnoreCase));
        }

        if (scopedProjectCodes is not null)
        {
            filtered = filtered.Where(r =>
                r.RawProjectCode is not null && scopedProjectCodes.Contains(r.RawProjectCode));
        }

        return filtered.ToList();
    }

    private static bool TryParsePoItemId(string? notes, out int poItemId)
    {
        poItemId = 0;
        if (string.IsNullOrWhiteSpace(notes))
            return false;
        if (!notes.StartsWith(PurchaseOrderReceiptService.PoItemNotePrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        return int.TryParse(
            notes.AsSpan(PurchaseOrderReceiptService.PoItemNotePrefix.Length).Trim(),
            out poItemId);
    }
}
