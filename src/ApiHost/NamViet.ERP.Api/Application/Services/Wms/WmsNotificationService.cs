using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IWmsNotificationService
{
    Task<WmsPendingNotificationsDto> GetPendingAsync(
        IReadOnlyCollection<string> permissions, CancellationToken ct = default);
}

public sealed class WmsNotificationService(WarehouseDbContext db) : IWmsNotificationService
{
    public async Task<WmsPendingNotificationsDto> GetPendingAsync(
        IReadOnlyCollection<string> permissions, CancellationToken ct = default)
    {
        var canImport = permissions.Contains("wms.imports.view:all");
        var canExport = permissions.Contains("wms.exports.view:all");
        var canTransfer = permissions.Contains("wms.transfers.view:all");
        var canStocktake = permissions.Contains("wms.stocktakes.view:all");
        var canApproveEstimateL1 = permissions.Contains("purchasing.estimates.approve_l1");
        var canApproveEstimateL2 = permissions.Contains("purchasing.estimates.approve_l2");
        var canApprovePlanL1 = permissions.Contains("purchasing.plans.approve_l1");
        var canApprovePlanL2 = permissions.Contains("purchasing.plans.approve_l2");
        var canApproveOrderL1 = permissions.Contains("purchasing.orders.approve_l1");
        var canApproveOrderL2 = permissions.Contains("purchasing.orders.approve_l2");
        var canPayPayment = permissions.Contains("purchasing.payments.pay");
        var canViewWarranty = permissions.Contains("purchasing.warranties.view");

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

        if (canApproveEstimateL2)
        {
            var l2Query = db.PurchaseEstimates
                .AsNoTracking()
                .Where(e => e.Status == PurchaseEstimateStatuses.PendingApproval
                            && db.PurchaseEstimateApprovals.Any(a => a.EstimateId == e.Id && a.Level == 2 && a.Status == "pending")
                            && !db.PurchaseEstimateApprovals.Any(a => a.EstimateId == e.Id && a.Level < 2 && a.Status == "pending"));

            estimateCount += await l2Query.CountAsync(ct);

            var rows = await l2Query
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
                $"estimate-l2:{r.Id:N}",
                "estimate",
                r.Code,
                "Dự toán chờ duyệt cấp 2",
                $"/operations/estimate-procurement/{r.Code}",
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

        var ordered = items
            .OrderByDescending(x => x.SortAt)
            .Take(30)
            .Select(x => x.Dto)
            .ToList();

        return new WmsPendingNotificationsDto(
            importCount + exportCount + transferCount + stocktakeCount + estimateCount + planCount + orderCount + paymentCount + warrantyExpiringCount,
            importCount,
            exportCount,
            transferCount,
            stocktakeCount,
            ordered,
            estimateCount,
            planCount,
            orderCount,
            paymentCount,
            warrantyExpiringCount);
    }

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
        var utc = createdAt.Kind switch
        {
            DateTimeKind.Utc => createdAt,
            DateTimeKind.Local => createdAt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(createdAt, DateTimeKind.Utc),
        };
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
}
