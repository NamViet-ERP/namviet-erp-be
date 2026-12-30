using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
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

        Assert.Equal(3, result.TotalCount);
        Assert.Equal(1, result.ImportCount);
        Assert.Equal(1, result.PlanCount);
        Assert.Equal(0, result.EstimateCount);
        Assert.Equal(1, result.OrderCount);
        Assert.Equal(0, result.PaymentCount);

        Assert.Contains(result.Items, i => i.Kind == "plan" && i.Title == "KHMH chờ duyệt cấp 2" && i.Route == "/purchasing/factory");
        Assert.Contains(result.Items, i => i.Kind == "order" && i.Title == "Đơn hàng (PO) chờ duyệt cấp 2" && i.Route == "/purchasing/orders/PO-001");
        Assert.DoesNotContain(result.Items, i => i.Kind == "payment");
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

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(1, result.ImportCount);
        Assert.Equal(0, result.PlanCount);
        Assert.Equal(0, result.EstimateCount);
        Assert.Equal(0, result.OrderCount);
        Assert.Equal(1, result.PaymentCount);
        Assert.Contains(result.Items, i => i.Kind == "import");
        Assert.Contains(result.Items, i => i.Kind == "payment" && i.Title == "DNTT chờ thanh toán" && i.Route == "/purchasing/payments/DNTT-001");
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

    [Fact]
    public async Task PoShortage_and_PoDefect_are_separated_and_respect_po_and_defect_closure()
    {
        await using var db = CreateDb();
        var now = DateTime.UtcNow;

        db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-OPEN",
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.Partial,
                ProjectCode = "PRJ-01",
                UpdatedAt = now,
            },
            new PurchaseOrder
            {
                Code = "PO-DONE",
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.Complete,
                ProjectCode = "PRJ-01",
                UpdatedAt = now,
            });

        db.PurchaseDefects.AddRange(
            new PurchaseDefect
            {
                TicketCode = "HL-OPEN",
                PoCode = "PO-OPEN",
                ImportTicketCode = "NK-DEFECT-OPEN",
                Status = PurchaseDefectStatuses.Pending,
                CreatedByName = "Thủ kho A",
            },
            new PurchaseDefect
            {
                TicketCode = "HL-CLOSED",
                PoCode = "PO-OPEN",
                ImportTicketCode = "NK-DEFECT-CLOSED",
                Status = PurchaseDefectStatuses.Approved,
                CauseSource = PurchaseDefectCauseSources.Supplier,
                SupplierFeedback = "Đã đổi mới",
                HandlingMethod = PurchaseDefectHandlingMethods.Replace,
                CreatedByName = "Thủ kho A",
            });

        db.WarehouseTransactions.AddRange(
            // Shortage on open PO -> should emit po_shortage only
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-SHORT-OPEN",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Approved,
                IsDirectProcurement = false,
                ReferenceCode = "PO-OPEN",
                ShortageReport = "Thiếu 5 cây thép D16",
                ApprovedByName = "Thủ kho A",
                ApprovedAt = now,
                CreatedAt = now,
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "NK-SHORT-OPEN",
                        MaterialCode = "VT-01",
                        Quantity = 5,
                        ShortageQty = 5,
                    },
                ],
            },
            // Shortage on completed PO -> should NOT emit po_shortage
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-SHORT-DONE",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Approved,
                IsDirectProcurement = false,
                ReferenceCode = "PO-DONE",
                ShortageReport = "Thiếu nhưng PO đã đóng",
                ApprovedAt = now,
                CreatedAt = now,
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "NK-SHORT-DONE",
                        MaterialCode = "VT-02",
                        Quantity = 1,
                        ShortageQty = 1,
                    },
                ],
            },
            // Defect with open HL -> should emit po_defect only
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-DEFECT-OPEN",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Approved,
                IsDirectProcurement = false,
                ReferenceCode = "PO-OPEN",
                LinkedDefectTicketCode = "HL-OPEN",
                ApprovedByName = "Thủ kho B",
                ApprovedAt = now.AddMinutes(-5),
                CreatedAt = now.AddMinutes(-5),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "NK-DEFECT-OPEN",
                        MaterialCode = "VT-03",
                        Quantity = 8,
                        DefectQty = 2,
                    },
                ],
            },
            // Defect with processed HL -> should NOT emit po_defect
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-DEFECT-CLOSED",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Approved,
                IsDirectProcurement = false,
                ReferenceCode = "PO-OPEN",
                LinkedDefectTicketCode = "HL-CLOSED",
                ApprovedAt = now.AddMinutes(-10),
                CreatedAt = now.AddMinutes(-10),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "NK-DEFECT-CLOSED",
                        MaterialCode = "VT-04",
                        Quantity = 10,
                        DefectQty = 1,
                    },
                ],
            });

        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);
        var result = await svc.GetPendingAsync(["purchasing.orders.view"]);

        Assert.Equal(1, result.PoShortageCount);
        Assert.Equal(1, result.PoDefectCount);
        Assert.Equal(0, result.PoCommentCount);
        Assert.Equal(2, result.TotalCount);

        var shortage = Assert.Single(result.Items, i => i.Kind == "po_shortage");
        Assert.Equal("po-shortage:NK-SHORT-OPEN", shortage.Id);
        Assert.Equal("PO-OPEN", shortage.VoucherCode);
        Assert.Equal("Thiếu 5 cây thép D16", shortage.Message);
        Assert.Equal("/purchasing/orders/PO-OPEN", shortage.Route);
        Assert.Equal("NK-SHORT-OPEN · 1 dòng thiếu", shortage.ContextLabel);
        Assert.Equal("Thủ kho A", shortage.CreatedByName);

        var defect = Assert.Single(result.Items, i => i.Kind == "po_defect");
        Assert.Equal("po-defect:NK-DEFECT-OPEN", defect.Id);
        Assert.Equal("PO-OPEN", defect.VoucherCode);
        Assert.Equal("Phiếu NK-DEFECT-OPEN ghi nhận hàng lỗi", defect.Message);
        Assert.Equal("/purchasing/orders/PO-OPEN", defect.Route);
        Assert.Equal("NK-DEFECT-OPEN · HL-OPEN", defect.ContextLabel);
        Assert.Equal("Thủ kho B", defect.CreatedByName);
    }

    [Fact]
    public async Task PoComment_groups_latest_per_po_and_excludes_current_user()
    {
        await using var db = CreateDb();
        var now = DateTime.UtcNow;
        var currentUserId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();

        db.PurchaseOrderComments.AddRange(
            new PurchaseOrderComment
            {
                Id = Guid.NewGuid(),
                PoCode = "PO-001",
                AuthorUserId = otherUserId,
                AuthorName = "NV Cung ứng",
                Body = "Bình luận cũ",
                CreatedAt = now.AddHours(-2),
            },
            new PurchaseOrderComment
            {
                Id = Guid.NewGuid(),
                PoCode = "PO-001",
                AuthorUserId = otherUserId,
                AuthorName = "NV Cung ứng",
                Body = "Bình luận mới nhất trên PO-001",
                CreatedAt = now.AddMinutes(-10),
            },
            new PurchaseOrderComment
            {
                Id = Guid.NewGuid(),
                PoCode = "PO-002",
                AuthorUserId = currentUserId,
                AuthorName = "Thủ kho A",
                Body = "Tin nhắn của chính mình",
                CreatedAt = now.AddMinutes(-5),
            },
            new PurchaseOrderComment
            {
                Id = Guid.NewGuid(),
                PoCode = "PO-003",
                AuthorUserId = otherUserId,
                AuthorName = "NV Cung ứng",
                Body = "Bình luận quá hạn 7 ngày",
                CreatedAt = now.AddDays(-8),
            });

        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db, new StubCurrentUser(currentUserId));
        var result = await svc.GetPendingAsync(["wms.imports.view:all"]);

        Assert.Equal(1, result.PoCommentCount);
        Assert.Equal(0, result.PoShortageCount);
        Assert.Equal(0, result.PoDefectCount);
        Assert.Equal(1, result.TotalCount);

        var item = Assert.Single(result.Items, i => i.Kind == "po_comment");
        Assert.Equal("PO-001", item.VoucherCode);
        Assert.Equal("Bình luận mới trên đơn hàng", item.Title);
        Assert.Equal("Bình luận mới nhất trên PO-001", item.Message);
        Assert.Equal("/warehouse/import", item.Route);
        Assert.Equal("NV Cung ứng", item.CreatedByName);

        var poViewerResult = await svc.GetPendingAsync(["purchasing.orders.view"]);
        var poViewerItem = Assert.Single(poViewerResult.Items, i => i.Kind == "po_comment");
        Assert.Equal("/purchasing/orders/PO-001", poViewerItem.Route);
    }

    [Fact]
    public async Task Pending_plan_and_po_revisions_appear_for_l1_and_l2_approvers_with_revision_routes()
    {
        await using var db = CreateDb();
        var now = DateTime.UtcNow;

        db.PurchasePlans.AddRange(
            new PurchasePlan
            {
                Code = "KHMH-REV-1",
                Kind = PurchasePlanKinds.Plan,
                Status = PurchasePlanStatuses.Approved,
                ProjectCode = "PRJ-01",
                UpdatedAt = now,
            },
            new PurchasePlan
            {
                Code = "MHPS-REV-1",
                Kind = PurchasePlanKinds.Adhoc,
                Status = PurchasePlanStatuses.Approved,
                ProjectCode = "PRJ-01",
                UpdatedAt = now,
            });

        var planRevL1 = new PurchasePlanRevision
        {
            PlanCode = "KHMH-REV-1",
            RevisionNumber = 2,
            Status = PurchasePlanRevisionStatuses.PendingL1,
            Reason = "Tăng số lượng",
            CreatedByName = "NV Cung ứng",
            UpdatedAt = now,
        };
        var adhocRevL2 = new PurchasePlanRevision
        {
            PlanCode = "MHPS-REV-1",
            RevisionNumber = 3,
            Status = PurchasePlanRevisionStatuses.PendingL2,
            Reason = "Bổ sung vật tư",
            CreatedByName = "NV Cung ứng",
            UpdatedAt = now,
        };
        db.PurchasePlanRevisions.AddRange(planRevL1, adhocRevL2);

        db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-REV-1",
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                ProjectCode = "PRJ-01",
                SupplierNameSnapshot = "NCC A",
                UpdatedAt = now,
            },
            new PurchaseOrder
            {
                Code = "PO-REV-2",
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                ProjectCode = "PRJ-01",
                SupplierNameSnapshot = "NCC B",
                UpdatedAt = now,
            });

        var poRevL1 = new PurchaseOrderRevision
        {
            PoCode = "PO-REV-1",
            RevisionNumber = 2,
            Status = PurchaseOrderRevisionStatuses.PendingL1,
            Reason = "Sửa đơn giá",
            CreatedByName = "NV Cung ứng",
            UpdatedAt = now,
        };
        var poRevL2 = new PurchaseOrderRevision
        {
            PoCode = "PO-REV-2",
            RevisionNumber = 2,
            Status = PurchaseOrderRevisionStatuses.PendingL2,
            Reason = "Sửa ngày giao",
            CreatedByName = "NV Cung ứng",
            UpdatedAt = now,
        };
        db.PurchaseOrderRevisions.AddRange(poRevL1, poRevL2);
        await db.SaveChangesAsync();

        var svc = new WmsNotificationService(db);

        var l1Result = await svc.GetPendingAsync(["purchasing.plans.approve_l1", "purchasing.orders.approve_l1"]);
        Assert.Equal(1, l1Result.PlanCount);
        Assert.Equal(1, l1Result.OrderCount);
        Assert.Contains(l1Result.Items, i =>
            i.Id == $"plan-rev-l1:KHMH-REV-1:{planRevL1.Id}"
            && i.Title == "Điều chỉnh KHMH v2 chờ duyệt cấp 1"
            && i.Route == $"/purchasing/plans/KHMH-REV-1?revisionId={planRevL1.Id}");
        Assert.Contains(l1Result.Items, i =>
            i.Id == $"order-rev-l1:PO-REV-1:{poRevL1.Id}"
            && i.Title == "Điều chỉnh PO v2 chờ duyệt cấp 1"
            && i.Route == $"/purchasing/orders/PO-REV-1?revisionId={poRevL1.Id}");

        var l2Result = await svc.GetPendingAsync(["purchasing.plans.approve_l2", "purchasing.orders.approve_l2"]);
        Assert.Equal(1, l2Result.PlanCount);
        Assert.Equal(1, l2Result.OrderCount);
        Assert.Contains(l2Result.Items, i =>
            i.Id == $"plan-rev-l2:MHPS-REV-1:{adhocRevL2.Id}"
            && i.Title == "Điều chỉnh MHPS v3 chờ duyệt cấp 2"
            && i.Route == $"/purchasing/adhoc/MHPS-REV-1?revisionId={adhocRevL2.Id}");
        Assert.Contains(l2Result.Items, i =>
            i.Id == $"order-rev-l2:PO-REV-2:{poRevL2.Id}"
            && i.Title == "Điều chỉnh PO v2 chờ duyệt cấp 2"
            && i.Route == $"/purchasing/orders/PO-REV-2?revisionId={poRevL2.Id}");
    }

    private sealed class StubCurrentUser(Guid id) : ICurrentUser
    {
        public Guid Id { get; } = id;
        public string Email => "test@namviet.vn";
        public string Name => "Test User";
        public string EmployeeCode => "NV01";
        public int? EmployeeId => 1;
        public IReadOnlyList<string> Roles => [];
        public IReadOnlyList<string> Permissions => [];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => false;
        public bool HasPermission(string permission) => false;
    }
}
