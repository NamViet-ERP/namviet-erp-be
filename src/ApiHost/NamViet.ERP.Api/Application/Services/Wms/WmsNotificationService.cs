using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IWmsNotificationService
{
    Task<WmsPendingNotificationsDto> GetPendingAsync(
        IReadOnlyCollection<string> permissions, CancellationToken ct = default);

    Task<WmsNotificationHistoryDto> GetHistoryAsync(
        IReadOnlyCollection<string> permissions, int limit = 30, CancellationToken ct = default);
}

public sealed class WmsNotificationService(
    WarehouseDbContext db,
    ICurrentUser? currentUser = null) : IWmsNotificationService
{
    public async Task<WmsPendingNotificationsDto> GetPendingAsync(
        IReadOnlyCollection<string> permissions, CancellationToken ct = default)
    {
        var canImport = permissions.Contains("wms.imports.view:all");
        var canImportInvoiceAlert = permissions.Contains("wms.imports.invoice")
            || permissions.Contains("wms.imports.invoice_confirm");
        var canExport = permissions.Contains("wms.exports.view:all");
        var canTransfer = permissions.Contains("wms.transfers.view:all");
        var canStocktake = permissions.Contains("wms.stocktakes.view:all");
        var canApproveEstimateL1 = permissions.Contains("purchasing.estimates.approve_l1");
        var canApprovePlanL1 = permissions.Contains("purchasing.plans.approve_l1");
        var canApprovePlanL2 = permissions.Contains("purchasing.plans.approve_l2");
        var canApproveOrderL1 = permissions.Contains("purchasing.orders.approve_l1");
        var canApproveOrderL2 = permissions.Contains("purchasing.orders.approve_l2");
        var canPayPayment = permissions.Contains("purchasing.payments.pay");
        var canViewWarranty = permissions.Contains("purchasing.warranties.view");
        var canViewArrivalPlans = permissions.Contains("purchasing.arrival_plans.view");
        var canViewPurchasingOrders = permissions.Contains("purchasing.orders.view");
        var canViewPoShortage = canViewPurchasingOrders
            || permissions.Contains("purchasing.orders.update");
        var canViewPoDefect = canViewPoShortage || canViewWarranty;
        var canViewPoComments = canViewPurchasingOrders
            || canImport
            || permissions.Contains("wms.imports.approve");
        var canViewArrivalAlerts = canImport
            || canViewArrivalPlans
            || canApprovePlanL1
            || canApproveOrderL1
            || canApprovePlanL2
            || canApproveOrderL2;

        var items = new List<(DateTime SortAt, WmsNotificationItemDto Dto)>();
        var importCount = 0;
        var exportCount = 0;
        var transferCount = 0;
        var stocktakeCount = 0;
        var estimateCount = 0;
        var planCount = 0;
        var orderCount = 0;
        var paymentCount = 0;
        var warrantyExpiringCount = 0;
        var arrivalOverdueCount = 0;
        var arrivalDueCount = 0;
        var poShortageCount = 0;
        var poDefectCount = 0;
        var poCommentCount = 0;

        if (canImport)
        {
            importCount = await db.WarehouseTransactions.CountAsync(
                t => t.TransactionType == TransactionType.Import
                     && t.ApprovalStatus == ApprovalStatus.Pending
                     && !t.IsDirectProcurement, ct);

            var rows = await db.WarehouseTransactions
                .AsNoTracking()
                .Where(t => t.TransactionType == TransactionType.Import
                            && t.ApprovalStatus == ApprovalStatus.Pending
                            && !t.IsDirectProcurement)
                .OrderByDescending(t => t.CreatedAt)
                .Take(15)
                .Select(t => new
                {
                    t.TicketCode,
                    ProjectCode = t.BeneficiaryProjectCode ?? t.ProjectCode,
                    t.CreatedByName,
                    t.CreatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"import:{r.TicketCode}",
                "import",
                r.TicketCode,
                "Phiếu nhập chờ duyệt",
                "/warehouse/import",
                r.CreatedAt,
                r.ProjectCode,
                r.CreatedByName)));
        }

        if (canImportInvoiceAlert)
        {
            var resetQuery = db.WarehouseTransactions
                .AsNoTracking()
                .Where(t => t.TransactionType == TransactionType.Import
                            && t.ApprovalStatus != ApprovalStatus.Approved
                            && !t.IsInvoiced
                            && !string.IsNullOrWhiteSpace(t.InvoiceNumber));

            importCount += await resetQuery.CountAsync(ct);

            var resetRows = await resetQuery
                .OrderByDescending(t => t.UpdatedAt)
                .Take(15)
                .Select(t => new
                {
                    t.TicketCode,
                    t.InvoiceNumber,
                    ProjectCode = t.BeneficiaryProjectCode ?? t.ProjectCode,
                    t.CreatedByName,
                    t.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(resetRows.Select(r =>
            {
                var invNo = r.InvoiceNumber!.Trim();
                var contextLabel = string.IsNullOrWhiteSpace(r.ProjectCode)
                    ? $"Số HĐ: {invNo}"
                    : $"{r.ProjectCode} · Số HĐ: {invNo}";
                return ToCustomItem(
                    $"import-invoice-reset:{r.TicketCode}",
                    "import",
                    r.TicketCode,
                    "Phiếu nhập có hóa đơn vừa bị hủy duyệt",
                    $"Phiếu {r.TicketCode} (HĐ {invNo}) vừa bị hủy duyệt, trạng thái hóa đơn đã đặt lại Chưa xuất hóa đơn",
                    "/warehouse/import",
                    r.UpdatedAt,
                    contextLabel,
                    r.CreatedByName);
            }));
        }

        if (canExport)
        {
            exportCount = await db.WarehouseTransactions.CountAsync(
                t => t.TransactionType == TransactionType.Export
                     && t.ApprovalStatus == ApprovalStatus.Pending, ct);

            var rows = await db.WarehouseTransactions
                .AsNoTracking()
                .Where(t => t.TransactionType == TransactionType.Export
                            && t.ApprovalStatus == ApprovalStatus.Pending)
                .OrderByDescending(t => t.CreatedAt)
                .Take(15)
                .Select(t => new
                {
                    t.TicketCode,
                    ProjectCode = t.BeneficiaryProjectCode ?? t.ProjectCode,
                    t.CreatedByName,
                    t.CreatedAt,
                    t.IsDirectProcurement,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"export:{r.TicketCode}",
                "export",
                r.TicketCode,
                r.IsDirectProcurement ? "Xuất thẳng chờ duyệt" : "Phiếu xuất chờ duyệt",
                "/warehouse/export",
                r.CreatedAt,
                r.ProjectCode,
                r.CreatedByName)));
        }

        if (canTransfer)
        {
            transferCount = await db.WarehouseTransactions.CountAsync(
                t => t.TransactionType == TransactionType.Transfer
                     && t.ApprovalStatus == ApprovalStatus.Pending, ct);

            var rows = await db.WarehouseTransactions
                .AsNoTracking()
                .Where(t => t.TransactionType == TransactionType.Transfer
                            && t.ApprovalStatus == ApprovalStatus.Pending)
                .OrderByDescending(t => t.CreatedAt)
                .Take(15)
                .Select(t => new
                {
                    t.TicketCode,
                    ProjectCode = t.BeneficiaryProjectCode ?? t.ProjectCode,
                    t.CreatedByName,
                    t.CreatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"transfer:{r.TicketCode}",
                "transfer",
                r.TicketCode,
                "Phiếu chuyển chờ duyệt",
                "/warehouse/transfer",
                r.CreatedAt,
                r.ProjectCode,
                r.CreatedByName)));
        }

        if (canStocktake)
        {
            stocktakeCount = await db.Stocktakes.CountAsync(s => s.Status == "pending", ct);

            var rows = await db.Stocktakes
                .AsNoTracking()
                .Where(s => s.Status == "pending")
                .OrderByDescending(s => s.CreatedAt)
                .Take(15)
                .Select(s => new
                {
                    s.VoucherCode,
                    s.WarehouseName,
                    s.CreatedByName,
                    s.CreatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"stocktake:{r.VoucherCode}",
                "stocktake",
                r.VoucherCode,
                "Phiếu kiểm kê chờ duyệt",
                "/stocktake/list",
                r.CreatedAt,
                r.WarehouseName,
                r.CreatedByName)));
        }

        if (canApproveEstimateL1)
        {
            estimateCount += await db.PurchaseEstimates.CountAsync(
                e => e.Status == PurchaseEstimateStatuses.PendingApproval, ct);

            var rows = await db.PurchaseEstimates
                .AsNoTracking()
                .Where(e => e.Status == PurchaseEstimateStatuses.PendingApproval)
                .OrderByDescending(e => e.UpdatedAt)
                .Take(15)
                .Select(e => new
                {
                    e.Id,
                    e.Code,
                    e.ProjectCode,
                    e.Title,
                    e.UpdatedByName,
                    e.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"estimate:{r.Id:N}",
                "estimate",
                r.Code,
                "Dự toán chờ duyệt",
                $"/purchasing/estimate-procurement/{r.Id}",
                r.UpdatedAt,
                string.IsNullOrWhiteSpace(r.Title) ? r.ProjectCode : $"{r.ProjectCode} · {r.Title}",
                r.UpdatedByName)));
        }

        if (canApprovePlanL1)
        {
            planCount += await db.PurchasePlans.CountAsync(p => p.Status == "pending_l1", ct);

            var rows = await db.PurchasePlans
                .AsNoTracking()
                .Where(p => p.Status == "pending_l1")
                .OrderByDescending(p => p.UpdatedAt)
                .Take(15)
                .Select(p => new
                {
                    p.Code,
                    p.TargetScope,
                    p.ProjectCode,
                    p.Note,
                    p.CreatedByName,
                    p.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"plan-l1:{r.Code}",
                "plan",
                r.Code,
                "KHMH chờ duyệt cấp 1",
                r.TargetScope == "factory" ? "/purchasing/factory" : $"/purchasing/plans/{r.Code}",
                r.UpdatedAt,
                string.IsNullOrWhiteSpace(r.Note) ? r.ProjectCode : $"{r.ProjectCode} · {r.Note}",
                r.CreatedByName)));

            planCount += await AddPendingPlanRevisionNotificationsAsync(
                PurchasePlanRevisionStatuses.PendingL1, 1, items, ct);
        }

        if (canApprovePlanL2)
        {
            planCount += await db.PurchasePlans.CountAsync(p => p.Status == "pending_l2", ct);

            var rows = await db.PurchasePlans
                .AsNoTracking()
                .Where(p => p.Status == "pending_l2")
                .OrderByDescending(p => p.UpdatedAt)
                .Take(15)
                .Select(p => new
                {
                    p.Code,
                    p.TargetScope,
                    p.ProjectCode,
                    p.Note,
                    p.CreatedByName,
                    p.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"plan-l2:{r.Code}",
                "plan",
                r.Code,
                "KHMH chờ duyệt cấp 2",
                r.TargetScope == "factory" ? "/purchasing/factory" : $"/purchasing/plans/{r.Code}",
                r.UpdatedAt,
                string.IsNullOrWhiteSpace(r.Note) ? r.ProjectCode : $"{r.ProjectCode} · {r.Note}",
                r.CreatedByName)));

            planCount += await AddPendingPlanRevisionNotificationsAsync(
                PurchasePlanRevisionStatuses.PendingL2, 2, items, ct);
        }

        if (canApproveOrderL1)
        {
            orderCount += await db.PurchaseOrders.CountAsync(
                o => o.ApprovalStatus == PurchaseOrderApprovalStatuses.PendingL1, ct);

            var rows = await db.PurchaseOrders
                .AsNoTracking()
                .Where(o => o.ApprovalStatus == PurchaseOrderApprovalStatuses.PendingL1)
                .OrderByDescending(o => o.UpdatedAt)
                .Take(15)
                .Select(o => new
                {
                    o.Code,
                    o.ProjectCode,
                    o.SupplierNameSnapshot,
                    o.CreatedByName,
                    o.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"order-l1:{r.Code}",
                "order",
                r.Code,
                "Đơn hàng (PO) chờ duyệt cấp 1",
                $"/purchasing/orders/{r.Code}",
                r.UpdatedAt,
                string.IsNullOrWhiteSpace(r.SupplierNameSnapshot) ? r.ProjectCode : $"{r.ProjectCode} · {r.SupplierNameSnapshot}",
                r.CreatedByName)));

            orderCount += await AddPendingOrderRevisionNotificationsAsync(
                PurchaseOrderRevisionStatuses.PendingL1, 1, items, ct);
        }

        if (canApproveOrderL2)
        {
            orderCount += await db.PurchaseOrders.CountAsync(
                o => o.ApprovalStatus == PurchaseOrderApprovalStatuses.PendingL2, ct);

            var rows = await db.PurchaseOrders
                .AsNoTracking()
                .Where(o => o.ApprovalStatus == PurchaseOrderApprovalStatuses.PendingL2)
                .OrderByDescending(o => o.UpdatedAt)
                .Take(15)
                .Select(o => new
                {
                    o.Code,
                    o.ProjectCode,
                    o.SupplierNameSnapshot,
                    o.CreatedByName,
                    o.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"order-l2:{r.Code}",
                "order",
                r.Code,
                "Đơn hàng (PO) chờ duyệt cấp 2",
                $"/purchasing/orders/{r.Code}",
                r.UpdatedAt,
                string.IsNullOrWhiteSpace(r.SupplierNameSnapshot) ? r.ProjectCode : $"{r.ProjectCode} · {r.SupplierNameSnapshot}",
                r.CreatedByName)));

            orderCount += await AddPendingOrderRevisionNotificationsAsync(
                PurchaseOrderRevisionStatuses.PendingL2, 2, items, ct);
        }

        if (canPayPayment)
        {
            paymentCount = await db.PurchasePayments.CountAsync(p => p.Status == "submitted", ct);

            var rows = await db.PurchasePayments
                .AsNoTracking()
                .Where(p => p.Status == "submitted")
                .OrderByDescending(p => p.UpdatedAt)
                .Take(15)
                .Select(p => new
                {
                    p.Code,
                    p.SupplierNameSnapshot,
                    p.CreatedByName,
                    p.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(r => ToItem(
                $"payment:{r.Code}",
                "payment",
                r.Code,
                "DNTT chờ thanh toán",
                $"/purchasing/payments/{r.Code}",
                r.UpdatedAt,
                r.SupplierNameSnapshot,
                r.CreatedByName)));
        }

        if (canViewWarranty)
        {
            var today = VietnamClock.Today;
            var expiringCutoff = today.AddDays(30);
            var expiringQuery = db.PurchaseWarranties
                .AsNoTracking()
                .Where(w => w.Status != PurchaseWarrantyStatuses.Void
                            && w.WarrantyEndDate != null
                            && w.WarrantyEndDate >= today
                            && w.WarrantyEndDate <= expiringCutoff);

            warrantyExpiringCount = await expiringQuery.CountAsync(ct);

            var rows = await expiringQuery
                .OrderBy(w => w.WarrantyEndDate)
                .ThenBy(w => w.Code)
                .Take(10)
                .Select(w => new
                {
                    w.Code,
                    w.MaterialName,
                    w.WarrantyEndDate,
                    w.SupplierName,
                    w.UpdatedAt,
                })
                .ToListAsync(ct);

            items.AddRange(rows.Select(w =>
            {
                var days = w.WarrantyEndDate!.Value.DayNumber - today.DayNumber;
                return ToItem(
                    $"warranty-expiring:{w.Code}",
                    "warranty_expiring",
                    w.Code,
                    "Bảo hành sắp hết hạn",
                    "/purchasing/warranties",
                    w.UpdatedAt,
                    $"{w.MaterialName} · Còn {days} ngày ({w.WarrantyEndDate:dd/MM/yyyy})",
                    w.SupplierName);
            }));
        }

        if (canViewArrivalAlerts)
        {
            var today = VietnamClock.Today;
            var dueCutoff = today.AddDays(3);
            var arrivalRows = await ArrivalPlanQueryHelper.LoadOpenArrivalLinesAsync(db, ct: ct);

            var overdueRows = arrivalRows
                .Where(r => r.ExpectedDeliveryDate.HasValue && r.ExpectedDeliveryDate.Value < today)
                .OrderBy(r => r.ExpectedDeliveryDate)
                .ToList();

            var dueRows = arrivalRows
                .Where(r => r.ExpectedDeliveryDate.HasValue
                            && r.ExpectedDeliveryDate.Value >= today
                            && r.ExpectedDeliveryDate.Value <= dueCutoff)
                .OrderBy(r => r.ExpectedDeliveryDate)
                .ToList();

            arrivalOverdueCount = overdueRows.Count;
            arrivalDueCount = dueRows.Count;

            items.AddRange(overdueRows.Take(10).Select(r =>
            {
                var delayDays = today.DayNumber - r.ExpectedDeliveryDate!.Value.DayNumber;
                var refCode = r.PendingReceiptCode ?? r.PoCode ?? r.PlanCode;
                return ToItem(
                    $"arrival-overdue:{r.SourceType}:{r.LineId}:{refCode}",
                    "arrival_overdue",
                    string.IsNullOrWhiteSpace(refCode) ? r.ProjectCode : refCode,
                    "Hàng về trễ hạn",
                    "/warehouse/arrival-plans",
                    r.SortAt,
                    $"{r.ProjectCode} · {r.ProductName} · Trễ {delayDays} ngày ({r.ExpectedDeliveryDate:dd/MM/yyyy})",
                    r.PurchaseSupplierName);
            }));

            items.AddRange(dueRows.Take(10).Select(r =>
            {
                var days = r.ExpectedDeliveryDate!.Value.DayNumber - today.DayNumber;
                var dayLabel = days == 0 ? "Hôm nay" : $"Còn {days} ngày";
                var refCode = r.PendingReceiptCode ?? r.PoCode ?? r.PlanCode;
                return ToItem(
                    $"arrival-due:{r.SourceType}:{r.LineId}:{refCode}",
                    "arrival_due",
                    string.IsNullOrWhiteSpace(refCode) ? r.ProjectCode : refCode,
                    "Hàng sắp về / đến hạn",
                    "/warehouse/arrival-plans",
                    r.SortAt,
                    $"{r.ProjectCode} · {r.ProductName} · {dayLabel} ({r.ExpectedDeliveryDate:dd/MM/yyyy})",
                    r.PurchaseSupplierName);
            }));
        }

        if (canViewPoShortage)
        {
            var shortageCutoff = DateTime.UtcNow.AddDays(-14);
            var shortageImports = await db.WarehouseTransactions
                .AsNoTracking()
                .Where(t => t.TransactionType == TransactionType.Import
                            && !t.IsDirectProcurement
                            && t.ApprovalStatus == ApprovalStatus.Approved
                            && !string.IsNullOrWhiteSpace(t.ReferenceCode)
                            && (t.ApprovedAt ?? t.CreatedAt) >= shortageCutoff
                            && t.Items.Any(i => i.ShortageQty > 0))
                .OrderByDescending(t => t.ApprovedAt ?? t.CreatedAt)
                .Select(t => new
                {
                    t.TicketCode,
                    PoCode = t.ReferenceCode!,
                    t.ShortageReport,
                    t.ApprovedByName,
                    t.CreatedByName,
                    SortAt = t.ApprovedAt ?? t.CreatedAt,
                    ShortageLineCount = t.Items.Count(i => i.ShortageQty > 0),
                })
                .ToListAsync(ct);

            if (shortageImports.Count > 0)
            {
                var candidatePoCodes = shortageImports
                    .Select(x => x.PoCode.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var openPoCodes = (await db.PurchaseOrders
                        .AsNoTracking()
                        .Where(o => candidatePoCodes.Contains(o.Code)
                                    && o.DeliveryStatus != PurchaseOrderDeliveryStatuses.Complete
                                    && o.ApprovalStatus != PurchaseOrderApprovalStatuses.Cancelled)
                        .Select(o => o.Code)
                        .ToListAsync(ct))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var matchedShortages = shortageImports
                    .Where(r => openPoCodes.Contains(r.PoCode.Trim()))
                    .ToList();

                poShortageCount = matchedShortages.Count;

                items.AddRange(matchedShortages.Take(10).Select(r =>
                {
                    var poCode = r.PoCode.Trim();
                    return ToCustomItem(
                        $"po-shortage:{r.TicketCode}",
                        "po_shortage",
                        poCode,
                        "Phiếu nhập giao thiếu",
                        string.IsNullOrWhiteSpace(r.ShortageReport)
                            ? $"Phiếu {r.TicketCode} giao thiếu hàng"
                            : r.ShortageReport,
                        $"/purchasing/orders/{poCode}",
                        r.SortAt,
                        $"{r.TicketCode} · {r.ShortageLineCount} dòng thiếu",
                        r.ApprovedByName ?? r.CreatedByName);
                }));
            }
        }

        if (canViewPoDefect)
        {
            var defectCutoff = DateTime.UtcNow.AddDays(-14);
            var defectImports = await db.WarehouseTransactions
                .AsNoTracking()
                .Where(t => t.TransactionType == TransactionType.Import
                            && !t.IsDirectProcurement
                            && t.ApprovalStatus == ApprovalStatus.Approved
                            && !string.IsNullOrWhiteSpace(t.ReferenceCode)
                            && (t.ApprovedAt ?? t.CreatedAt) >= defectCutoff
                            && (t.Items.Any(i => i.DefectQty > 0)
                                || !string.IsNullOrWhiteSpace(t.LinkedDefectTicketCode)))
                .OrderByDescending(t => t.ApprovedAt ?? t.CreatedAt)
                .Select(t => new
                {
                    t.TicketCode,
                    PoCode = t.ReferenceCode!,
                    t.LinkedDefectTicketCode,
                    t.ApprovedByName,
                    t.CreatedByName,
                    SortAt = t.ApprovedAt ?? t.CreatedAt,
                })
                .ToListAsync(ct);

            if (defectImports.Count > 0)
            {
                var linkedCodes = defectImports
                    .Where(x => !string.IsNullOrWhiteSpace(x.LinkedDefectTicketCode))
                    .Select(x => x.LinkedDefectTicketCode!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var closedDefectCodes = linkedCodes.Count == 0
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : (await db.PurchaseDefects
                            .AsNoTracking()
                            .Where(d => linkedCodes.Contains(d.TicketCode)
                                        && (d.Status == PurchaseDefectStatuses.Rejected
                                            || (d.Status == PurchaseDefectStatuses.Approved
                                                && !string.IsNullOrWhiteSpace(d.CauseSource)
                                                && !string.IsNullOrWhiteSpace(d.SupplierFeedback)
                                                && !string.IsNullOrWhiteSpace(d.HandlingMethod))))
                            .Select(d => d.TicketCode)
                            .ToListAsync(ct))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var matchedDefects = defectImports
                    .Where(r => string.IsNullOrWhiteSpace(r.LinkedDefectTicketCode)
                                || !closedDefectCodes.Contains(r.LinkedDefectTicketCode.Trim()))
                    .ToList();

                poDefectCount = matchedDefects.Count;

                items.AddRange(matchedDefects.Take(10).Select(r =>
                {
                    var poCode = r.PoCode.Trim();
                    return ToCustomItem(
                        $"po-defect:{r.TicketCode}",
                        "po_defect",
                        poCode,
                        "Phiếu nhập có hàng lỗi",
                        $"Phiếu {r.TicketCode} ghi nhận hàng lỗi",
                        $"/purchasing/orders/{poCode}",
                        r.SortAt,
                        !string.IsNullOrWhiteSpace(r.LinkedDefectTicketCode)
                            ? $"{r.TicketCode} · {r.LinkedDefectTicketCode}"
                            : r.TicketCode,
                        r.ApprovedByName ?? r.CreatedByName);
                }));
            }
        }

        if (canViewPoComments)
        {
            var commentCutoff = DateTime.UtcNow.AddDays(-7);
            var isAuth = currentUser?.IsAuthenticated == true;
            var currentUserId = isAuth ? currentUser!.Id : Guid.Empty;

            var commentRows = await db.PurchaseOrderComments
                .AsNoTracking()
                .Where(c => c.DeletedAt == null
                            && c.CreatedAt >= commentCutoff
                            && (!isAuth || c.AuthorUserId != currentUserId))
                .OrderByDescending(c => c.CreatedAt)
                .Select(c => new
                {
                    c.Id,
                    c.PoCode,
                    c.AuthorName,
                    c.Body,
                    c.CreatedAt,
                })
                .ToListAsync(ct);

            var latestPerPo = commentRows
                .GroupBy(c => c.PoCode, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            poCommentCount = latestPerPo.Count;

            items.AddRange(latestPerPo.Take(10).Select(r =>
            {
                var contextLabel = r.Body.Length > 80 ? r.Body[..80] + "…" : r.Body;
                var commentRoute = canViewPurchasingOrders
                    ? $"/purchasing/orders/{r.PoCode}"
                    : "/warehouse/import";
                return ToCustomItem(
                    $"po-comment:{r.PoCode}:{r.Id}",
                    "po_comment",
                    r.PoCode,
                    "Bình luận mới trên đơn hàng",
                    r.Body,
                    commentRoute,
                    r.CreatedAt,
                    contextLabel,
                    r.AuthorName);
            }));
        }

        var ordered = items
            .OrderByDescending(x => x.SortAt)
            .Take(30)
            .Select(x => x.Dto)
            .ToList();

        return new WmsPendingNotificationsDto(
            importCount + exportCount + transferCount + stocktakeCount + estimateCount + planCount + orderCount + paymentCount + warrantyExpiringCount + arrivalOverdueCount + arrivalDueCount + poShortageCount + poDefectCount + poCommentCount,
            importCount,
            exportCount,
            transferCount,
            stocktakeCount,
            ordered,
            estimateCount,
            planCount,
            orderCount,
            paymentCount,
            warrantyExpiringCount,
            arrivalOverdueCount,
            arrivalDueCount,
            poShortageCount,
            poDefectCount,
            poCommentCount);
    }

    private static readonly string[] PurchasingHistoryPermissions =
    [
        "purchasing.orders.view",
        "purchasing.orders.approve_l1",
        "purchasing.orders.approve_l2",
        "purchasing.plans.view",
        "purchasing.plans.approve_l1",
        "purchasing.plans.approve_l2",
        "purchasing.estimates.view",
        "purchasing.estimates.approve_l1",
        "purchasing.payments.view",
        "purchasing.contracts.view",
    ];

    public async Task<WmsNotificationHistoryDto> GetHistoryAsync(
        IReadOnlyCollection<string> permissions, int limit = 30, CancellationToken ct = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 50);

        var allowedModules = new List<string>(2);
        if (PurchasingHistoryPermissions.Any(permissions.Contains))
            allowedModules.Add(ActivityModules.Purchasing);

        if (permissions.Any(p =>
                p.StartsWith("wms.", StringComparison.Ordinal)
                && p.EndsWith(".view:all", StringComparison.Ordinal)))
        {
            allowedModules.Add(ActivityModules.Wms);
        }

        if (allowedModules.Count == 0)
            return new WmsNotificationHistoryDto([]);

        var events = await db.ActivityEvents
            .AsNoTracking()
            .Where(e => allowedModules.Contains(e.Module))
            .OrderByDescending(e => e.OccurredAt)
            .ThenByDescending(e => e.Id)
            .Take(clampedLimit)
            .ToListAsync(ct);

        var items = events.Select(ToHistoryItem).ToList();
        return new WmsNotificationHistoryDto(items);
    }

    private static WmsNotificationItemDto ToHistoryItem(ActivityEvent ev)
    {
        var utc = NormalizeUtc(ev.OccurredAt);
        var vnTime = TimeZoneInfo.ConvertTimeFromUtc(utc, VietnamTimeZone);
        var code = ev.EntityCode?.Trim() ?? string.Empty;
        var context = string.IsNullOrWhiteSpace(ev.CategoryLabel) ? null : ev.CategoryLabel.Trim();
        var actor = string.IsNullOrWhiteSpace(ev.ActorName) ? null : ev.ActorName.Trim();

        return new WmsNotificationItemDto(
            $"hist:{ev.Id}",
            ResolveHistoryKind(ev.EntityType, ev.Action),
            code,
            ResolveHistoryTitle(ev.Action, context, ev.Message),
            ev.Message,
            ResolveHistoryRoute(ev.EntityType, code, ev.Module, ev.Action),
            vnTime.ToString("dd/MM/yyyy HH:mm"),
            context,
            actor);
    }

    private static string ResolveHistoryKind(string? entityType, string action)
    {
        var normalizedType = entityType?.Trim().ToLowerInvariant();
        if (normalizedType is not null)
        {
            return normalizedType switch
            {
                "purchase_order" => "order",
                "purchase_plan" => "plan",
                "purchase_payment" => "payment",
                "purchase_estimate" => "estimate",
                "purchase_contract" => "contract",
                "purchase_defect" => "defect",
                "warehouse_import" => "import",
                "warehouse_export" => "export",
                "warehouse_transfer" => "transfer",
                "warehouse_return" => "return",
                "warehouse_stocktake" or "stocktake" => "stocktake",
                _ => ResolveHistoryKindFromAction(action),
            };
        }

        return ResolveHistoryKindFromAction(action);
    }

    private static string ResolveHistoryKindFromAction(string action)
    {
        if (action.StartsWith("po.", StringComparison.OrdinalIgnoreCase)) return "order";
        if (action.StartsWith("plan.", StringComparison.OrdinalIgnoreCase)) return "plan";
        if (action.StartsWith("payment.", StringComparison.OrdinalIgnoreCase)) return "payment";
        if (action.StartsWith("estimate.", StringComparison.OrdinalIgnoreCase)) return "estimate";
        if (action.StartsWith("contract.", StringComparison.OrdinalIgnoreCase)) return "contract";
        if (action.StartsWith("defect.", StringComparison.OrdinalIgnoreCase)) return "defect";
        if (action.StartsWith("import.", StringComparison.OrdinalIgnoreCase)) return "import";
        if (action.StartsWith("export.", StringComparison.OrdinalIgnoreCase)) return "export";
        if (action.StartsWith("transfer.", StringComparison.OrdinalIgnoreCase)) return "transfer";
        if (action.StartsWith("return.", StringComparison.OrdinalIgnoreCase)) return "return";
        if (action.StartsWith("stocktake.", StringComparison.OrdinalIgnoreCase)) return "stocktake";
        return "activity";
    }

    private static string ResolveHistoryTitle(string action, string? fallbackCategory, string? message = null)
    {
        if (action == ActivityActions.ImportApproved && !string.IsNullOrWhiteSpace(message))
        {
            var trimmed = message.TrimStart();
            if (trimmed.StartsWith("Hủy duyệt", StringComparison.OrdinalIgnoreCase))
                return "Hủy duyệt phiếu nhập kho";
            if (trimmed.StartsWith("Hủy chờ duyệt", StringComparison.OrdinalIgnoreCase))
                return "Hủy chờ duyệt phiếu nhập kho";
        }

        return action switch
        {
            ActivityActions.PoCreated => "Tạo đơn hàng (PO)",
            ActivityActions.PoUpdated => "Cập nhật đơn hàng (PO)",
            ActivityActions.PoSubmitted => "Gửi duyệt đơn hàng (PO)",
            ActivityActions.PoApprovedL1 => "Duyệt cấp 1 đơn hàng (PO)",
            ActivityActions.PoApprovedL2 => "Duyệt cấp 2 đơn hàng (PO)",
            ActivityActions.PoApproved => "Duyệt đơn hàng (PO)",
            ActivityActions.PoUnapproved => "Hủy duyệt đơn hàng (PO)",
            ActivityActions.PoRejected => "Từ chối đơn hàng (PO)",
            ActivityActions.PoPlaced => "Đặt hàng nhà cung cấp",
            ActivityActions.PoCancelled => "Hủy đơn hàng (PO)",
            ActivityActions.PoCommented => "Bình luận đơn hàng (PO)",
            ActivityActions.PlanCreated => "Tạo kế hoạch mua hàng",
            ActivityActions.PlanUpdated => "Cập nhật kế hoạch mua hàng",
            ActivityActions.PlanDeleted => "Xóa kế hoạch mua hàng",
            ActivityActions.PaymentCreated => "Tạo đề nghị thanh toán",
            ActivityActions.PaymentSubmitted => "Gửi duyệt đề nghị thanh toán",
            ActivityActions.PaymentPaid => "Thanh toán ĐNTT",
            ActivityActions.PaymentCancelled => "Hủy đề nghị thanh toán",
            ActivityActions.ImportCreated => "Tạo phiếu nhập kho",
            ActivityActions.ImportSubmitted => "Chốt dự kiến phiếu nhập kho",
            ActivityActions.ImportApproved => "Duyệt phiếu nhập kho",
            ActivityActions.ImportUnapproved => "Hủy duyệt phiếu nhập kho",
            ActivityActions.ImportCancelledToDraft => "Hủy chờ duyệt phiếu nhập kho",
            ActivityActions.ImportDeleted => "Hủy phiếu nhập kho",
            ActivityActions.ExportCreated => "Tạo phiếu xuất kho",
            ActivityActions.ExportSubmitted => "Chốt dự kiến phiếu xuất kho",
            ActivityActions.ExportApproved => "Duyệt phiếu xuất kho",
            ActivityActions.ExportDeleted => "Hủy phiếu xuất kho",
            ActivityActions.TransferCreated => "Tạo phiếu chuyển kho",
            ActivityActions.TransferSubmitted => "Chốt dự kiến phiếu chuyển kho",
            ActivityActions.TransferApproved => "Duyệt phiếu chuyển kho",
            ActivityActions.TransferDeleted => "Hủy phiếu chuyển kho",
            ActivityActions.ReturnCreated => "Tạo phiếu hoàn trả",
            ActivityActions.ReturnApproved => "Duyệt phiếu hoàn trả",
            ActivityActions.StocktakeCreated => "Tạo phiếu kiểm kê",
            ActivityActions.StocktakeApproved => "Duyệt phiếu kiểm kê",
            ActivityActions.DefectCreated => "Tạo phiếu hàng lỗi",
            ActivityActions.DefectApproved => "Duyệt phiếu hàng lỗi",
            ActivityActions.ContractCreated => "Tạo hợp đồng mua hàng",
            ActivityActions.EstimateCreated => "Tạo dự toán mua hàng",
            _ => !string.IsNullOrWhiteSpace(fallbackCategory) ? fallbackCategory : "Hoạt động hệ thống",
        };
    }

    private static string ResolveHistoryRoute(string? entityType, string code, string module, string action)
    {
        var hasCode = !string.IsNullOrWhiteSpace(code);
        var isAdhoc = code.StartsWith("MHPS-", StringComparison.OrdinalIgnoreCase);
        return entityType?.Trim().ToLowerInvariant() switch
        {
            "purchase_order" => hasCode ? $"/purchasing/orders/{code}" : "/purchasing/orders",
            "purchase_plan" => string.Equals(action, ActivityActions.PlanDeleted, StringComparison.OrdinalIgnoreCase)
                ? (isAdhoc ? "/purchasing/adhoc" : "/purchasing/plans")
                : hasCode
                    ? (isAdhoc ? $"/purchasing/adhoc/{code}" : $"/purchasing/plans/{code}")
                    : "/purchasing/plans",
            "purchase_payment" => hasCode ? $"/purchasing/payments/{code}" : "/purchasing/payments",
            "purchase_estimate" => hasCode ? $"/purchasing/estimates/{code}" : "/purchasing/estimates",
            "purchase_contract" => "/purchasing/contracts",
            "purchase_defect" => "/warehouse/defects",
            "warehouse_import" => "/warehouse/import",
            "warehouse_export" => "/warehouse/export",
            "warehouse_transfer" => "/warehouse/transfer",
            "warehouse_return" => "/warehouse/returns",
            "warehouse_stocktake" or "stocktake" => "/stocktake/list",
            _ => string.Equals(module, ActivityModules.Purchasing, StringComparison.OrdinalIgnoreCase)
                ? "/purchasing/orders"
                : "/warehouse/import",
        };
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    private static readonly TimeZoneInfo VietnamTimeZone = ResolveVietnamTimeZone();

    private static TimeZoneInfo ResolveVietnamTimeZone()
    {
        foreach (var id in new[] { "Asia/Ho_Chi_Minh", "SE Asia Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone(
            "GMT+7",
            TimeSpan.FromHours(7),
            "Vietnam Standard Time",
            "Vietnam Standard Time");
    }

    private static (DateTime SortAt, WmsNotificationItemDto Dto) ToItem(
        string id,
        string kind,
        string voucherCode,
        string title,
        string route,
        DateTime createdAt,
        string? contextLabel,
        string? createdByName)
    {
        var utc = NormalizeUtc(createdAt);
        var vnTime = TimeZoneInfo.ConvertTimeFromUtc(utc, VietnamTimeZone);

        var context = string.IsNullOrWhiteSpace(contextLabel) ? null : contextLabel.Trim();
        var actor = string.IsNullOrWhiteSpace(createdByName) ? null : createdByName.Trim();
        var message = string.Join(
            " - ",
            new[] { voucherCode, context, actor }.Where(part => !string.IsNullOrWhiteSpace(part)));

        var dto = new WmsNotificationItemDto(
            id,
            kind,
            voucherCode,
            title,
            message,
            route,
            vnTime.ToString("dd/MM/yyyy HH:mm"),
            context,
            actor);

        return (utc, dto);
    }

    private static (DateTime SortAt, WmsNotificationItemDto Dto) ToCustomItem(
        string id,
        string kind,
        string voucherCode,
        string title,
        string message,
        string route,
        DateTime sortAt,
        string? contextLabel,
        string? createdByName)
    {
        var utc = NormalizeUtc(sortAt);
        var vnTime = TimeZoneInfo.ConvertTimeFromUtc(utc, VietnamTimeZone);
        var context = string.IsNullOrWhiteSpace(contextLabel) ? null : contextLabel.Trim();
        var actor = string.IsNullOrWhiteSpace(createdByName) ? null : createdByName.Trim();

        var dto = new WmsNotificationItemDto(
            id,
            kind,
            voucherCode,
            title,
            message,
            route,
            vnTime.ToString("dd/MM/yyyy HH:mm"),
            context,
            actor);

        return (utc, dto);
    }

    private async Task<int> AddPendingPlanRevisionNotificationsAsync(
        string status,
        int level,
        List<(DateTime SortAt, WmsNotificationItemDto Dto)> items,
        CancellationToken ct)
    {
        var query = db.PurchasePlanRevisions.AsNoTracking()
            .Where(r => r.Status == status
                        && r.Plan.DeletedAt == null
                        && r.Plan.SupersededByPlanCode == null);

        var count = await query.CountAsync(ct);
        if (count == 0) return 0;

        var rows = await query
            .OrderByDescending(r => r.UpdatedAt)
            .Take(15)
            .Select(r => new
            {
                r.Id,
                r.PlanCode,
                r.RevisionNumber,
                r.Reason,
                r.CreatedByName,
                r.UpdatedAt,
                r.Plan.Kind,
                r.Plan.ProjectCode,
            })
            .ToListAsync(ct);

        items.AddRange(rows.Select(r =>
        {
            var isAdhoc = r.Kind == PurchasePlanKinds.Adhoc;
            var title = isAdhoc
                ? $"Điều chỉnh MHPS v{r.RevisionNumber} chờ duyệt cấp {level}"
                : $"Điều chỉnh KHMH v{r.RevisionNumber} chờ duyệt cấp {level}";
            var route = isAdhoc
                ? $"/purchasing/adhoc/{r.PlanCode}?revisionId={r.Id}"
                : $"/purchasing/plans/{r.PlanCode}?revisionId={r.Id}";
            var context = string.Join(
                " · ",
                new[] { r.ProjectCode, r.Reason }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return ToItem(
                $"plan-rev-l{level}:{r.PlanCode}:{r.Id}",
                "plan",
                r.PlanCode,
                title,
                route,
                r.UpdatedAt,
                context,
                r.CreatedByName);
        }));

        return count;
    }

    private async Task<int> AddPendingOrderRevisionNotificationsAsync(
        string status,
        int level,
        List<(DateTime SortAt, WmsNotificationItemDto Dto)> items,
        CancellationToken ct)
    {
        var query = db.PurchaseOrderRevisions.AsNoTracking()
            .Where(r => r.Status == status
                        && r.PurchaseOrder.DeletedAt == null);

        var count = await query.CountAsync(ct);
        if (count == 0) return 0;

        var rows = await query
            .OrderByDescending(r => r.UpdatedAt)
            .Take(15)
            .Select(r => new
            {
                r.Id,
                r.PoCode,
                r.RevisionNumber,
                r.Reason,
                r.CreatedByName,
                r.UpdatedAt,
                r.PurchaseOrder.ProjectCode,
                r.PurchaseOrder.SupplierNameSnapshot,
            })
            .ToListAsync(ct);

        items.AddRange(rows.Select(r =>
        {
            var context = string.Join(
                " · ",
                new[]
                {
                    r.ProjectCode,
                    string.IsNullOrWhiteSpace(r.Reason) ? r.SupplierNameSnapshot : r.Reason,
                }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return ToItem(
                $"order-rev-l{level}:{r.PoCode}:{r.Id}",
                "order",
                r.PoCode,
                $"Điều chỉnh PO v{r.RevisionNumber} chờ duyệt cấp {level}",
                $"/purchasing/orders/{r.PoCode}?revisionId={r.Id}",
                r.UpdatedAt,
                context,
                r.CreatedByName);
        }));

        return count;
    }
}
