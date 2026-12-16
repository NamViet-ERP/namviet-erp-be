using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Time;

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

        Assert.Equal(4, result.TotalCount);
        Assert.Equal(1, result.ImportCount);
        Assert.Equal(1, result.PlanCount);
        Assert.Equal(0, result.EstimateCount);
        Assert.Equal(1, result.OrderCount);
        Assert.Equal(1, result.PaymentCount);

        Assert.Contains(result.Items, i => i.Kind == "plan" && i.Title == "KHMH chờ duyệt cấp 2" && i.Route == "/purchasing/factory");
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

    [Fact]
    public async Task History_returns_recent_events_in_descending_order_with_vietnamese_titles_and_routes()
    {
        await using var db = CreateDb();
        db.ActivityEvents.AddRange(
            new ActivityEvent
            {
                Id = 101,
                OccurredAt = new DateTime(2026, 12, 1, 2, 15, 0, DateTimeKind.Utc),
                ActorName = "Nguyễn Văn A",
                Module = ActivityModules.Purchasing,
                Action = ActivityActions.PlanCreated,
                EntityType = "purchase_plan",
                EntityCode = "MHPS-2026-001",
                Message = "Tạo phiếu mua hàng phát sinh [MHPS-2026-001]",
                CategoryLabel = ActivityCategories.Plan,
            },
            new ActivityEvent
            {
                Id = 102,
                OccurredAt = new DateTime(2026, 12, 2, 3, 30, 0, DateTimeKind.Utc),
                ActorName = "Trần Thị B",
                Module = ActivityModules.Wms,
                Action = ActivityActions.ImportApproved,
                EntityType = "warehouse_import",
                EntityCode = "PN-2026-009",
                Message = "Duyệt phiếu nhập [PN-2026-009]",
                CategoryLabel = ActivityCategories.Import,
            },
            new ActivityEvent
            {
                Id = 103,
                OccurredAt = new DateTime(2026, 12, 3, 8, 5, 0, DateTimeKind.Utc),
                ActorName = "Lê Minh C",
                Module = ActivityModules.Purchasing,
                Action = ActivityActions.PoApprovedL2,
                EntityType = "purchase_order",
                EntityCode = "PO-2026-042",
                Message = "Duyệt cấp 2 đơn hàng [PO-2026-042]",
                CategoryLabel = ActivityCategories.Order,
            });
        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);
        var result = await svc.GetHistoryAsync(["purchasing.orders.view", "wms.imports.view:all"]);

        Assert.Equal(3, result.Items.Count);

        var first = result.Items[0];
        Assert.Equal("hist:103", first.Id);
        Assert.Equal("order", first.Kind);
        Assert.Equal("PO-2026-042", first.VoucherCode);
        Assert.Equal("Duyệt cấp 2 đơn hàng (PO)", first.Title);
        Assert.Equal("Duyệt cấp 2 đơn hàng [PO-2026-042]", first.Message);
        Assert.Equal("/purchasing/orders/PO-2026-042", first.Route);
        Assert.Equal("03/12/2026 15:05", first.TimeLabel);
        Assert.Equal("Lê Minh C", first.CreatedByName);

        var second = result.Items[1];
        Assert.Equal("hist:102", second.Id);
        Assert.Equal("import", second.Kind);
        Assert.Equal("PN-2026-009", second.VoucherCode);
        Assert.Equal("Duyệt phiếu nhập kho", second.Title);
        Assert.Equal("/warehouse/import", second.Route);
        Assert.Equal("Trần Thị B", second.CreatedByName);

        var third = result.Items[2];
        Assert.Equal("hist:101", third.Id);
        Assert.Equal("plan", third.Kind);
        Assert.Equal("MHPS-2026-001", third.VoucherCode);
        Assert.Equal("Tạo kế hoạch mua hàng", third.Title);
        Assert.Equal("/purchasing/adhoc/MHPS-2026-001", third.Route);
        Assert.Equal("Nguyễn Văn A", third.CreatedByName);
    }

    [Fact]
    public async Task History_scopes_by_module_permissions_and_returns_empty_for_unauthorized_user()
    {
        await using var db = CreateDb();
        db.ActivityEvents.AddRange(
            new ActivityEvent
            {
                Id = 201,
                OccurredAt = new DateTime(2026, 12, 4, 1, 0, 0, DateTimeKind.Utc),
                ActorName = "NV Cung ứng",
                Module = ActivityModules.Purchasing,
                Action = ActivityActions.PoSubmitted,
                EntityType = "purchase_order",
                EntityCode = "PO-2026-050",
                Message = "Gửi duyệt đơn hàng [PO-2026-050]",
                CategoryLabel = ActivityCategories.Order,
            },
            new ActivityEvent
            {
                Id = 202,
                OccurredAt = new DateTime(2026, 12, 4, 2, 0, 0, DateTimeKind.Utc),
                ActorName = "Thủ kho",
                Module = ActivityModules.Wms,
                Action = ActivityActions.ImportSubmitted,
                EntityType = "warehouse_import",
                EntityCode = "PN-2026-050",
                Message = "Chốt dự kiến phiếu nhập [PN-2026-050]",
                CategoryLabel = ActivityCategories.Import,
            });
        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);

        var purchasingOnly = await svc.GetHistoryAsync(["purchasing.orders.approve_l1"]);
        Assert.Single(purchasingOnly.Items);
        Assert.Equal("PO-2026-050", purchasingOnly.Items[0].VoucherCode);
        Assert.Equal("Gửi duyệt đơn hàng (PO)", purchasingOnly.Items[0].Title);

        var wmsOnly = await svc.GetHistoryAsync(["wms.exports.view:all"]);
        Assert.Single(wmsOnly.Items);
        Assert.Equal("PN-2026-050", wmsOnly.Items[0].VoucherCode);

        var unauthorized = await svc.GetHistoryAsync(["projects.view"]);
        Assert.Empty(unauthorized.Items);
    }

    [Fact]
    public async Task History_maps_plan_deleted_to_vietnamese_title_and_list_route()
    {
        await using var db = CreateDb();
        db.ActivityEvents.AddRange(
            new ActivityEvent
            {
                Id = 301,
                OccurredAt = new DateTime(2026, 12, 5, 1, 0, 0, DateTimeKind.Utc),
                ActorName = "Admin",
                Module = ActivityModules.Purchasing,
                Action = ActivityActions.PlanDeleted,
                EntityType = "purchase_plan",
                EntityCode = "KHMH-2026-099",
                Message = "Xóa kế hoạch mua hàng [KHMH-2026-099]",
                CategoryLabel = ActivityCategories.Plan,
            },
            new ActivityEvent
            {
                Id = 302,
                OccurredAt = new DateTime(2026, 12, 5, 2, 0, 0, DateTimeKind.Utc),
                ActorName = "Admin",
                Module = ActivityModules.Purchasing,
                Action = ActivityActions.PlanDeleted,
                EntityType = "purchase_plan",
                EntityCode = "MHPS-2026-011",
                Message = "Xóa kế hoạch mua hàng [MHPS-2026-011]",
                CategoryLabel = ActivityCategories.Plan,
            });
        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);
        var result = await svc.GetHistoryAsync(["purchasing.plans.view"]);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal("Xóa kế hoạch mua hàng", result.Items[0].Title);
        Assert.Equal("/purchasing/adhoc", result.Items[0].Route);
        Assert.Equal("Xóa kế hoạch mua hàng", result.Items[1].Title);
        Assert.Equal("/purchasing/plans", result.Items[1].Route);
    }

    [Fact]
    public async Task Arrival_overdue_and_due_notifications_are_returned_for_warehouse_l1_and_l2()
    {
        await using var db = CreateDb();
        var today = VietnamClock.Today;

        db.Projects.Add(new Project
        {
            ProjectCode = "PRJ-ARR",
            ProjectName = "Dự án Hàng Về",
        });

        db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-ARR-01",
            ProjectCode = "PRJ-ARR",
            PlanCode = "KHMH-ARR-01",
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            SupplierNameSnapshot = "NCC Thép Việt",
            UpdatedAt = DateTime.UtcNow,
            Items =
            [
                new PurchaseOrderItem
                {
                    PoCode = "PO-ARR-01",
                    Name = "Thép tấm 10mm",
                    Unit = "Tấm",
                    Ordered = 20,
                    Received = 0,
                    Defected = 0,
                    ExpectedDeliveryDate = today.AddDays(-2),
                },
                new PurchaseOrderItem
                {
                    PoCode = "PO-ARR-01",
                    Name = "Thép góc L50",
                    Unit = "Cây",
                    Ordered = 30,
                    Received = 0,
                    Defected = 0,
                    ExpectedDeliveryDate = today.AddDays(2),
                },
            ],
        });

        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);

        var roles = new[]
        {
            RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.WarehouseRole),
            RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.DepartmentManagerRole),
            RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.BodRole),
        };

        foreach (var perms in roles)
        {
            var result = await svc.GetPendingAsync(perms);
            Assert.Equal(1, result.ArrivalOverdueCount);
            Assert.Equal(1, result.ArrivalDueCount);
            Assert.Equal(2, result.TotalCount);

            Assert.Contains(result.Items, i =>
                i.Kind == "arrival_overdue"
                && i.Title == "Hàng về trễ hạn"
                && i.Route == "/warehouse/arrival-plans");
            Assert.Contains(result.Items, i =>
                i.Kind == "arrival_due"
                && i.Title == "Hàng sắp về / đến hạn"
                && i.Route == "/warehouse/arrival-plans");
        }
    }

    [Fact]
    public async Task History_maps_import_actions_and_legacy_unapprove_messages_to_accurate_titles()
    {
        await using var db = CreateDb();
        db.ActivityEvents.AddRange(
            new ActivityEvent
            {
                Id = 401,
                OccurredAt = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc),
                ActorName = "Thủ kho",
                Module = ActivityModules.Wms,
                Action = ActivityActions.ImportSubmitted,
                EntityType = "warehouse_import",
                EntityCode = "NK-0001",
                Message = "Chốt dự kiến phiếu nhập [NK-0001]",
                CategoryLabel = ActivityCategories.Import,
            },
            new ActivityEvent
            {
                Id = 402,
                OccurredAt = new DateTime(2026, 12, 10, 2, 0, 0, DateTimeKind.Utc),
                ActorName = "Thủ kho",
                Module = ActivityModules.Wms,
                Action = ActivityActions.ImportUnapproved,
                EntityType = "warehouse_import",
                EntityCode = "NK-0002",
                Message = "Hủy duyệt kho phiếu nhập hàng [NK-0002]",
                CategoryLabel = ActivityCategories.Import,
            },
            new ActivityEvent
            {
                Id = 403,
                OccurredAt = new DateTime(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc),
                ActorName = "Thủ kho",
                Module = ActivityModules.Wms,
                Action = ActivityActions.ImportCancelledToDraft,
                EntityType = "warehouse_import",
                EntityCode = "NK-0003",
                Message = "Hủy chờ duyệt phiếu nhập hàng [NK-0003] về Nháp",
                CategoryLabel = ActivityCategories.Import,
            },
            new ActivityEvent
            {
                Id = 404,
                OccurredAt = new DateTime(2026, 12, 10, 4, 0, 0, DateTimeKind.Utc),
                ActorName = "Thủ kho",
                Module = ActivityModules.Wms,
                Action = ActivityActions.ImportApproved,
                EntityType = "warehouse_import",
                EntityCode = "NK-0004",
                Message = "Hủy duyệt kho phiếu nhập hàng [NK-0004]",
                CategoryLabel = ActivityCategories.Import,
            },
            new ActivityEvent
            {
                Id = 405,
                OccurredAt = new DateTime(2026, 12, 10, 5, 0, 0, DateTimeKind.Utc),
                ActorName = "Thủ kho",
                Module = ActivityModules.Wms,
                Action = ActivityActions.ImportApproved,
                EntityType = "warehouse_import",
                EntityCode = "NK-0005",
                Message = "Hủy chờ duyệt phiếu nhập hàng [NK-0005] về Nháp",
                CategoryLabel = ActivityCategories.Import,
            });
        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);
        var result = await svc.GetHistoryAsync(["wms.imports.view:all"]);

        Assert.Equal(5, result.Items.Count);
        Assert.Equal("Hủy chờ duyệt phiếu nhập kho", result.Items.Single(i => i.VoucherCode == "NK-0005").Title);
        Assert.Equal("Hủy duyệt phiếu nhập kho", result.Items.Single(i => i.VoucherCode == "NK-0004").Title);
        Assert.Equal("Hủy chờ duyệt phiếu nhập kho", result.Items.Single(i => i.VoucherCode == "NK-0003").Title);
        Assert.Equal("Hủy duyệt phiếu nhập kho", result.Items.Single(i => i.VoucherCode == "NK-0002").Title);
        Assert.Equal("Chốt dự kiến phiếu nhập kho", result.Items.Single(i => i.VoucherCode == "NK-0001").Title);
    }
}
