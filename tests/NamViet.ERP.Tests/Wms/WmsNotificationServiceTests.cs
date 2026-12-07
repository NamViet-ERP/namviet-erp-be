using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Wms;

public class WmsNotificationServiceTests
{
    private static WarehouseDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"WmsNotif_{Guid.NewGuid():N}")
            .Options;
        return new WarehouseDbContext(options);
    }

    private static async Task SeedPendingItemsAsync(WarehouseDbContext db)
    {
        var now = DateTime.UtcNow;

        db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "PN-001",
            TransactionType = TransactionType.Import,
            ApprovalStatus = ApprovalStatus.Pending,
            IsDirectProcurement = false,
            ProjectCode = "PRJ-01",
            CreatedByName = "Thủ kho A",
            CreatedAt = now,
        });

        db.PurchasePlans.AddRange(
            new PurchasePlan
            {
                Code = "KHMH-L1",
                Status = "pending_l1",
                TargetScope = "project",
                ProjectCode = "PRJ-01",
                Note = "Kế hoạch L1",
                CreatedByName = "NV Cung ứng",
                UpdatedAt = now,
            },
            new PurchasePlan
            {
                Code = "KHMH-L2-FAC",
                Status = "pending_l2",
                TargetScope = "factory",
                ProjectCode = "FAC-01",
                Note = "Kế hoạch Nhà máy L2",
                CreatedByName = "Trưởng cung ứng",
                UpdatedAt = now,
            });

        db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-L1",
                ApprovalStatus = PurchaseOrderApprovalStatuses.PendingL1,
                ProjectCode = "PRJ-01",
                SupplierNameSnapshot = "NCC Hòa Phát",
                CreatedByName = "NV Cung ứng",
                UpdatedAt = now,
            },
            new PurchaseOrder
            {
                Code = "PO-001",
                ApprovalStatus = PurchaseOrderApprovalStatuses.PendingL2,
                ProjectCode = "PRJ-01",
                SupplierNameSnapshot = "NCC Hòa Phát",
                CreatedByName = "NV Cung ứng",
                UpdatedAt = now,
            });

        var estL2Id = Guid.NewGuid();
        db.PurchaseEstimates.Add(new PurchaseEstimate
        {
            Id = estL2Id,
            Code = "DT-L2",
            Status = PurchaseEstimateStatuses.PendingApproval,
            ProjectCode = "PRJ-01",
            Title = "Dự toán L2",
            UpdatedByName = "Trưởng phòng",
            UpdatedAt = now,
        });
        db.PurchaseEstimateApprovals.AddRange(
            new PurchaseEstimateApproval
            {
                Id = Guid.NewGuid(),
                EstimateId = estL2Id,
                Level = 1,
                Status = "approved",
            },
            new PurchaseEstimateApproval
            {
                Id = Guid.NewGuid(),
                EstimateId = estL2Id,
                Level = 2,
                Status = "pending",
            });

        db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-001",
            Status = "submitted",
            SupplierNameSnapshot = "NCC Hòa Phát",
            CreatedByName = "Kế toán",
            UpdatedAt = now,
        });

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Bod_receives_l2_plans_l2_estimates_po_and_payment_notifications()
    {
        await using var db = CreateDb();
        await SeedPendingItemsAsync(db);
        var svc = new WmsNotificationService(db);

        var bodPerms = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.BodRole);
        var result = await svc.GetPendingAsync(bodPerms);

        Assert.Equal(5, result.TotalCount);
        Assert.Equal(1, result.ImportCount);
        Assert.Equal(1, result.PlanCount);
        Assert.Equal(1, result.EstimateCount);
        Assert.Equal(1, result.OrderCount);
        Assert.Equal(1, result.PaymentCount);

        Assert.Contains(result.Items, i => i.Kind == "plan" && i.Title == "KHMH chờ duyệt cấp 2" && i.Route == "/purchasing/factory");
        Assert.Contains(result.Items, i => i.Kind == "estimate" && i.Title == "Dự toán chờ duyệt cấp 2" && i.Route == "/operations/estimate-procurement/DT-L2");
        Assert.Contains(result.Items, i => i.Kind == "order" && i.Title == "Đơn hàng (PO) chờ duyệt cấp 2" && i.Route == "/purchasing/orders/PO-001");
        Assert.Contains(result.Items, i => i.Kind == "payment" && i.Title == "DNTT chờ thanh toán" && i.Route == "/purchasing/payments/DNTT-001");
    }

    [Fact]
    public async Task DepartmentManager_receives_l1_plans_l1_estimates_and_po_notifications()
    {
        await using var db = CreateDb();
        await SeedPendingItemsAsync(db);
        var svc = new WmsNotificationService(db);

        var deptMgrPerms = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.DepartmentManagerRole);
        var result = await svc.GetPendingAsync(deptMgrPerms);

        Assert.Equal(4, result.TotalCount);
        Assert.Equal(1, result.ImportCount);
        Assert.Equal(1, result.PlanCount);
        Assert.Equal(1, result.EstimateCount);
        Assert.Equal(1, result.OrderCount);
        Assert.Equal(0, result.PaymentCount);

        Assert.Contains(result.Items, i => i.Kind == "plan" && i.Title == "KHMH chờ duyệt cấp 1" && i.Route == "/purchasing/plans/KHMH-L1");
        Assert.Contains(result.Items, i => i.Kind == "order" && i.Title == "Đơn hàng (PO) chờ duyệt cấp 2" && i.Route == "/purchasing/orders/PO-001");
    }

    [Fact]
    public async Task Accountant_receives_only_wms_view_notifications_and_zero_purchasing_approvals()
    {
        await using var db = CreateDb();
        await SeedPendingItemsAsync(db);
        var svc = new WmsNotificationService(db);

        var accountantPerms = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AccountantRole);
        var result = await svc.GetPendingAsync(accountantPerms);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.ImportCount);
        Assert.Equal(0, result.PlanCount);
        Assert.Equal(0, result.EstimateCount);
        Assert.Equal(0, result.OrderCount);
        Assert.Equal(0, result.PaymentCount);
        Assert.Single(result.Items);
        Assert.Equal("import", result.Items[0].Kind);
    }

    [Fact]
    public async Task WarehouseKeeper_receives_only_warehouse_notifications()
    {
        await using var db = CreateDb();
        await SeedPendingItemsAsync(db);
        var svc = new WmsNotificationService(db);

        var whPerms = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.WarehouseRole);
        var result = await svc.GetPendingAsync(whPerms);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.ImportCount);
        Assert.Single(result.Items);
        Assert.Equal("import", result.Items[0].Kind);
        Assert.Equal("PN-001", result.Items[0].VoucherCode);
    }

    [Fact]
    public async Task Notifications_convert_utc_to_vietnam_time_and_sort_by_actual_datetime_across_months()
    {
        await using var db = CreateDb();
        db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "PN-NOV",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Pending,
                IsDirectProcurement = false,
                ProjectCode = "PRJ-01",
                CreatedByName = "Thủ kho A",
                CreatedAt = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc),
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "PN-DEC",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Pending,
                IsDirectProcurement = false,
                ProjectCode = "PRJ-01",
                CreatedByName = "Thủ kho B",
                CreatedAt = new DateTime(2026, 12, 3, 7, 40, 0, DateTimeKind.Utc),
            });
        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);
        var result = await svc.GetPendingAsync(["wms.imports.view:all"]);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal("PN-DEC", result.Items[0].VoucherCode);
        Assert.Equal("03/12/2026 14:40", result.Items[0].TimeLabel);
        Assert.Equal("PN-NOV", result.Items[1].VoucherCode);
        Assert.Equal("30/11/2026 17:00", result.Items[1].TimeLabel);
    }
}
