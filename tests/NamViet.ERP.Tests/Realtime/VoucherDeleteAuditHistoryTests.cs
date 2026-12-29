using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Hubs;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Realtime;

public class VoucherDeleteAuditHistoryTests
{
    [Fact]
    public async Task NonAdmin_DeleteImport_And_CancelPoRemovingPendingNk_WritesWmsAuditAndNotificationHistory()
    {
        await using var harness = new AuditHarness();
        harness.CurrentUser.SetNonAdmin(
            "Nguyễn Văn Thủ Kho",
            ["Warehouse_Keeper"],
            ["wms.imports.view:all", "wms.imports.create", "purchasing.orders.view"]);

        var createdImport = await harness.Imports.CreateAsync(new CreateImportDto(
            VoucherCode: "",
            Date: "17/12/2026",
            Supplier: "Công ty TNHH Thép Hòa Phát",
            ReferenceCode: "",
            TotalValue: 5_000_000m,
            Status: "draft",
            WarehouseApproval: "pending",
            ApprovedBy: "",
            WarehouseKeeper: "Nguyễn Văn Thủ Kho",
            Items: [WmsVoucherTestContext.ImportLine(5m)],
            CreatedBy: "Nguyễn Văn Thủ Kho",
            Note: "Nhập vật tư công trình",
            WarehouseId: WmsWarehouseIds.General,
            IsDirectProcurement: false,
            Project: "DA-AUDIT-01"));

        var beforeDeleteUtc = DateTime.UtcNow.AddSeconds(-2);
        var deleted = await harness.Imports.DeleteAsync(createdImport.Id);
        Assert.True(deleted);
        var afterDeleteUtc = DateTime.UtcNow.AddSeconds(2);

        var importEvents = await harness.Db.ActivityEvents.AsNoTracking()
            .Where(e => e.Module == ActivityModules.Wms && e.EntityCode == createdImport.VoucherCode)
            .OrderBy(e => e.Id)
            .ToListAsync();
        Assert.Equal(2, importEvents.Count);

        var createdEvent = Assert.Single(importEvents, e => e.Action == ActivityActions.ImportCreated);
        Assert.Equal(ActivityCategories.Import, createdEvent.CategoryLabel);
        Assert.Equal("warehouse_import", createdEvent.EntityType);
        Assert.Equal("Nguyễn Văn Thủ Kho", createdEvent.ActorName);
        Assert.Equal($"Tạo phiếu nhập kho [{createdImport.VoucherCode}]", createdEvent.Message);

        var importEvent = Assert.Single(importEvents, e => e.Action == ActivityActions.ImportDeleted);
        Assert.Equal(ActivityCategories.Import, importEvent.CategoryLabel);
        Assert.Equal("warehouse_import", importEvent.EntityType);
        Assert.Equal("Nguyễn Văn Thủ Kho", importEvent.ActorName);
        Assert.Equal($"Đã hủy phiếu nhập kho [{createdImport.VoucherCode}]", importEvent.Message);
        Assert.InRange(importEvent.OccurredAt, beforeDeleteUtc, afterDeleteUtc);

        var history = await harness.Notifications.GetHistoryAsync(["wms.imports.view:all"]);
        var importHistoryItems = history.Items.Where(i => i.VoucherCode == createdImport.VoucherCode).ToList();
        Assert.Equal(2, importHistoryItems.Count);
        var createdHistItem = Assert.Single(importHistoryItems, i => i.Title == "Tạo phiếu nhập kho");
        Assert.Equal("Nguyễn Văn Thủ Kho", createdHistItem.CreatedByName);

        var importItem = Assert.Single(importHistoryItems, i => i.Title == "Hủy phiếu nhập kho");
        Assert.Equal("Nguyễn Văn Thủ Kho", importItem.CreatedByName);
        Assert.Equal(createdImport.VoucherCode, importItem.VoucherCode);
        Assert.Matches(@"^\d{2}/\d{2}/\d{4} \d{2}:\d{2}$", importItem.TimeLabel);
        Assert.Equal(ToVietnamTimeLabel(importEvent.OccurredAt), importItem.TimeLabel);

        // Now Non-Admin cancels a PO that has a pending NK (+ linked XK)
        var (poCode, pendingNkCode, pendingXkCode) = await harness.SeedPoWithPendingImportAndExportAsync(
            "PO-AUDIT-01", "NK-9001", "XK-9001");
        harness.CurrentUser.SetNonAdmin(
            "Trần Thị Cung Ứng",
            ["Procurement"],
            ["wms.imports.view:all", "purchasing.orders.view"]);

        await harness.Orders.CancelAsync(poCode, "NCC thay đổi tiến độ");

        var wmsEventsAfterPoCancel = await harness.Db.ActivityEvents.AsNoTracking()
            .Where(e => e.Module == ActivityModules.Wms && (e.EntityCode == pendingNkCode || e.EntityCode == pendingXkCode))
            .ToListAsync();
        Assert.Equal(2, wmsEventsAfterPoCancel.Count);

        var nkEvent = Assert.Single(wmsEventsAfterPoCancel, e => e.EntityCode == pendingNkCode);
        Assert.Equal(ActivityActions.ImportDeleted, nkEvent.Action);
        Assert.Equal(ActivityCategories.Import, nkEvent.CategoryLabel);
        Assert.Equal("warehouse_import", nkEvent.EntityType);
        Assert.Equal("Trần Thị Cung Ứng", nkEvent.ActorName);
        Assert.Contains(poCode, nkEvent.Message);

        var xkEvent = Assert.Single(wmsEventsAfterPoCancel, e => e.EntityCode == pendingXkCode);
        Assert.Equal(ActivityActions.ExportDeleted, xkEvent.Action);
        Assert.Equal(ActivityCategories.Export, xkEvent.CategoryLabel);
        Assert.Equal("warehouse_export", xkEvent.EntityType);
        Assert.Equal("Trần Thị Cung Ứng", xkEvent.ActorName);
        Assert.Contains(poCode, xkEvent.Message);

        var poEvent = await harness.Db.ActivityEvents.AsNoTracking()
            .SingleAsync(e => e.Module == ActivityModules.Purchasing && e.Action == ActivityActions.PoCancelled && e.EntityCode == poCode);
        Assert.Equal("Trần Thị Cung Ứng", poEvent.ActorName);

        var wmsHistory = await harness.Notifications.GetHistoryAsync(["wms.imports.view:all"]);
        var nkHist = Assert.Single(wmsHistory.Items, i => i.VoucherCode == pendingNkCode);
        Assert.Equal("Hủy phiếu nhập kho", nkHist.Title);
        Assert.Equal("Trần Thị Cung Ứng", nkHist.CreatedByName);
        Assert.Equal(ToVietnamTimeLabel(nkEvent.OccurredAt), nkHist.TimeLabel);

        var xkHist = Assert.Single(wmsHistory.Items, i => i.VoucherCode == pendingXkCode);
        Assert.Equal("Hủy phiếu xuất kho", xkHist.Title);
        Assert.Equal("Trần Thị Cung Ứng", xkHist.CreatedByName);
        Assert.Equal(ToVietnamTimeLabel(xkEvent.OccurredAt), xkHist.TimeLabel);
    }

    [Fact]
    public async Task NonAdmin_DeleteExportAndTransfer_WritesExportDeletedAndTransferDeletedInWmsModule()
    {
        await using var harness = new AuditHarness();
        harness.CurrentUser.SetNonAdmin(
            "Lê Minh Thủ Kho",
            ["Warehouse_Keeper"],
            ["wms.exports.view:all", "wms.transfers.view:all"]);

        var createdExport = await harness.Exports.CreateAsync(new CreateExportDto(
            VoucherCode: "",
            Date: "17/12/2026",
            SoCode: "SO-2026-01",
            Customer: "Ban Chỉ Huy Công Trình A",
            WarehouseId: WmsWarehouseIds.General,
            Items: [WmsVoucherTestContext.ExportLine(3m)],
            Status: "draft",
            CreatedBy: "Lê Minh Thủ Kho",
            Note: "Xuất vật tư nháp",
            Project: "DA-AUDIT-01"));

        var createdTransfer = await harness.Transfers.CreateAsync(new CreateTransferDto(
            VoucherCode: "",
            Date: "17/12/2026",
            FromWarehouseId: "DA-AUDIT-01",
            ToWarehouseId: WmsWarehouseIds.General,
            Items: [WmsVoucherTestContext.TransferLine(2m)],
            Status: "draft",
            CreatedBy: "Lê Minh Thủ Kho",
            Note: "Chuyển trả kho tổng",
            Project: "DA-AUDIT-01",
            ToProject: null));

        harness.Db.ActivityEvents.RemoveRange(harness.Db.ActivityEvents);
        await harness.Db.SaveChangesAsync();

        Assert.True(await harness.Exports.DeleteAsync(createdExport.Id));
        Assert.True(await harness.Transfers.DeleteAsync(createdTransfer.Id));

        var events = await harness.Db.ActivityEvents.AsNoTracking()
            .Where(e => e.Module == ActivityModules.Wms)
            .OrderBy(e => e.Id)
            .ToListAsync();
        Assert.Equal(2, events.Count);

        var exportEvent = Assert.Single(events, e => e.Action == ActivityActions.ExportDeleted);
        Assert.Equal(ActivityCategories.Export, exportEvent.CategoryLabel);
        Assert.Equal("warehouse_export", exportEvent.EntityType);
        Assert.Equal(createdExport.VoucherCode, exportEvent.EntityCode);
        Assert.Equal("Lê Minh Thủ Kho", exportEvent.ActorName);
        Assert.Equal($"Đã hủy phiếu xuất kho [{createdExport.VoucherCode}] · DA-AUDIT-01", exportEvent.Message);

        var transferEvent = Assert.Single(events, e => e.Action == ActivityActions.TransferDeleted);
        Assert.Equal(ActivityCategories.Transfer, transferEvent.CategoryLabel);
        Assert.Equal("warehouse_transfer", transferEvent.EntityType);
        Assert.Equal(createdTransfer.VoucherCode, transferEvent.EntityCode);
        Assert.Equal("Lê Minh Thủ Kho", transferEvent.ActorName);
        Assert.Equal($"Đã hủy phiếu chuyển kho [{createdTransfer.VoucherCode}] · DA-AUDIT-01", transferEvent.Message);

        var history = await harness.Notifications.GetHistoryAsync(["wms.exports.view:all", "wms.transfers.view:all"]);
        var exportHist = Assert.Single(history.Items, i => i.VoucherCode == createdExport.VoucherCode);
        Assert.Equal("Hủy phiếu xuất kho", exportHist.Title);
        Assert.Equal("Lê Minh Thủ Kho", exportHist.CreatedByName);
        Assert.Equal(ToVietnamTimeLabel(exportEvent.OccurredAt), exportHist.TimeLabel);

        var transferHist = Assert.Single(history.Items, i => i.VoucherCode == createdTransfer.VoucherCode);
        Assert.Equal("Hủy phiếu chuyển kho", transferHist.Title);
        Assert.Equal("Lê Minh Thủ Kho", transferHist.CreatedByName);
        Assert.Equal(ToVietnamTimeLabel(transferEvent.OccurredAt), transferHist.TimeLabel);
    }

    [Fact]
    public async Task Admin_DeleteOrCancel_ImportExportTransferPoPlanPayment_WritesZeroActivityEvents()
    {
        await using var harness = new AuditHarness();

        // Seed vouchers & purchasing documents first
        harness.CurrentUser.SetNonAdmin("Nhân Viên Nghiệp Vụ", ["Warehouse_Keeper"], []);

        var importDto = await harness.Imports.CreateAsync(new CreateImportDto(
            "", "17/12/2026", "Công ty TNHH Thép Hòa Phát", "", 5_000_000m,
            "draft", "pending", "", "Nhân Viên Nghiệp Vụ",
            [WmsVoucherTestContext.ImportLine(4m)], "Nhân Viên Nghiệp Vụ", "Phiếu nhập nháp",
            WmsWarehouseIds.General, false, "DA-AUDIT-01"));

        var exportDto = await harness.Exports.CreateAsync(new CreateExportDto(
            "", "17/12/2026", "SO-ADM-01", "Công trình A", WmsWarehouseIds.General,
            [WmsVoucherTestContext.ExportLine(2m)], "draft", "Nhân Viên Nghiệp Vụ", "Phiếu xuất nháp", "DA-AUDIT-01"));

        var transferDto = await harness.Transfers.CreateAsync(new CreateTransferDto(
            "", "17/12/2026", "DA-AUDIT-01", WmsWarehouseIds.General,
            [WmsVoucherTestContext.TransferLine(1m)], "draft", "Nhân Viên Nghiệp Vụ", "Phiếu chuyển nháp",
            "DA-AUDIT-01", null));

        var (poCode, _, _) = await harness.SeedPoWithPendingImportAndExportAsync(
            "PO-ADM-01", "NK-9101", "XK-9101");

        var planDto = await harness.Plans.CreateAsync(new CreatePurchasePlanRequest("DA-AUDIT-01", "KHMH kiểm định Admin"));

        var paymentPoCode = await harness.SeedApprovedPoWithInstallmentAsync("PO-PAY-ADM-01");
        var paymentDto = await harness.Payments.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: paymentPoCode,
            InvoiceNo: "HD-ADM-01",
            Amount: null,
            DueDate: new DateOnly(2026, 12, 31),
            Note: "DNTT kiểm định Admin",
            VatPercent: 0m));

        // Clear all creation events so we strictly observe delete/cancel behavior
        harness.Db.ActivityEvents.RemoveRange(harness.Db.ActivityEvents);
        await harness.Db.SaveChangesAsync();

        // Switch to Admin
        harness.CurrentUser.SetAdmin("Quản Trị Viên");

        Assert.True(await harness.Imports.DeleteAsync(importDto.Id, allowPendingForAdmin: true));
        Assert.True(await harness.Exports.DeleteAsync(exportDto.Id));
        Assert.True(await harness.Transfers.DeleteAsync(transferDto.Id));
        var cancelledPo = await harness.Orders.CancelAsync(poCode, "Admin dọn dẹp PO");
        Assert.Equal(PurchaseOrderApprovalStatuses.Cancelled, cancelledPo!.ApprovalStatus);
        Assert.True(await harness.Plans.DeleteAsync(planDto.Code));
        var cancelledPayment = await harness.Payments.CancelAsync(paymentDto.Code);
        Assert.Equal(PurchasePaymentStatuses.Cancelled, cancelledPayment.Status);

        var auditEvents = await harness.Db.ActivityEvents.AsNoTracking().ToListAsync();
        Assert.Empty(auditEvents);
    }

    [Fact]
    public async Task NonAdmin_DeletePlanAndCancelPayment_StillWritesAuditEvents()
    {
        await using var harness = new AuditHarness();
        harness.CurrentUser.SetNonAdmin("Phạm Thị Mua Hàng", ["Procurement"], []);

        var planDto = await harness.Plans.CreateAsync(new CreatePurchasePlanRequest("DA-AUDIT-01", "KHMH non-admin"));
        var poCode = await harness.SeedApprovedPoWithInstallmentAsync("PO-PAY-NA-01");
        var paymentDto = await harness.Payments.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: poCode,
            InvoiceNo: "HD-NA-01",
            Amount: null,
            DueDate: new DateOnly(2026, 12, 31),
            Note: "DNTT non-admin",
            VatPercent: 0m));

        harness.Db.ActivityEvents.RemoveRange(harness.Db.ActivityEvents);
        await harness.Db.SaveChangesAsync();

        Assert.True(await harness.Plans.DeleteAsync(planDto.Code));
        var cancelled = await harness.Payments.CancelAsync(paymentDto.Code);
        Assert.Equal(PurchasePaymentStatuses.Cancelled, cancelled.Status);

        var events = await harness.Db.ActivityEvents.AsNoTracking().ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.Action == ActivityActions.PlanDeleted && e.EntityCode == planDto.Code && e.ActorName == "Phạm Thị Mua Hàng");
        Assert.Contains(events, e => e.Action == ActivityActions.PaymentCancelled && e.EntityCode == paymentDto.Code && e.ActorName == "Phạm Thị Mua Hàng");
    }

    private static string ToVietnamTimeLabel(DateTime utc)
    {
        var normalized = utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var vnTz = TimeZoneInfo.CreateCustomTimeZone("GMT+7", TimeSpan.FromHours(7), "Vietnam Standard Time", "Vietnam Standard Time");
        return TimeZoneInfo.ConvertTimeFromUtc(normalized, vnTz).ToString("dd/MM/yyyy HH:mm");
    }

    private sealed class AuditHarness : IAsyncDisposable
    {
        public WarehouseDbContext Db { get; }
        public MutableAuditUser CurrentUser { get; } = new();
        public InventoryDomainService Inventory { get; }
        public ImportApplicationService Imports { get; }
        public ExportApplicationService Exports { get; }
        public TransferApplicationService Transfers { get; }
        public PurchasePlanService Plans { get; }
        public PurchaseOrderService Orders { get; }
        public PurchasePaymentService Payments { get; }
        public WmsNotificationService Notifications { get; }

        public AuditHarness()
        {
            var options = new DbContextOptionsBuilder<WarehouseDbContext>()
                .UseInMemoryDatabase($"voucher-audit-{Guid.NewGuid():N}")
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            Db = new WarehouseDbContext(options);

            Inventory = new InventoryDomainService(Db);
            var freeze = new StocktakeFreezeGuard(Db);
            var fileStorage = new FakeFileStorage();
            var activityWriter = new ActivityEventWriter(Db, CurrentUser, new NoOpActivityHubContext());

            Imports = new ImportApplicationService(
                Db, Inventory, new FakeProjectBudgetService(), freeze, CurrentUser,
                new PurchaseOrderReceiptService(Db, new FakePurchaseWarrantyService()),
                new FakePurchaseDefectApplicationService(),
                new FakeSupplierDeliveryEvaluationService(),
                fileStorage, activityWriter);

            Exports = new ExportApplicationService(
                Db, Inventory, freeze, CurrentUser, new FakeWmsCatalogQueryService(), Imports, activityWriter);

            Transfers = new TransferApplicationService(
                Db, Inventory, freeze, CurrentUser, activityWriter);

            Plans = new PurchasePlanService(
                Db, new PurchasePlanCodeGenerator(Db), CurrentUser, activityWriter,
                new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator(), Inventory);

            Orders = new PurchaseOrderService(
                Db, new PurchaseOrderCodeGenerator(Db), Plans, CurrentUser, activityWriter, fileStorage,
                new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator(), Inventory);

            Payments = new PurchasePaymentService(
                Db, new PurchasePaymentCodeGenerator(Db), CurrentUser, activityWriter,
                new CreatePurchasePaymentRequestValidator());

            Notifications = new WmsNotificationService(Db);

            SeedBaseline();
        }

        private void SeedBaseline()
        {
            Db.WmsWarehouses.Add(new WmsWarehouse
            {
                Id = WmsWarehouseIds.General,
                Code = "KHO-TONG",
                Name = "Kho tổng",
                Group = "Kho tổng",
                Address = "TP.HCM",
                Branch = "HCM",
                Manager = "Thủ kho",
                Status = "active",
            });
            Db.WmsSettings.Add(new WmsSetting
            {
                Key = WmsSettingsKeys.GeneralWarehouseId,
                Value = WmsWarehouseIds.General,
            });
            Db.Projects.Add(new Project
            {
                ProjectCode = "DA-AUDIT-01",
                ProjectName = "Dự án Kiểm Định Audit",
                PmName = "Nguyễn Văn Quản Lý",
                StartDate = new DateOnly(2026, 1, 1),
                Status = ProjectStatus.Active,
            });
            Db.Materials.Add(new Material
            {
                MaterialCode = "MAT-001",
                MaterialName = "Ống thép D50 Hòa Phát",
                CategoryId = 1,
                Unit = "Cây",
                IsActive = true,
            });
            Db.Suppliers.Add(new Supplier
            {
                Id = 1,
                SupplierCode = "NCC-HOAPHAT",
                SupplierName = "Công ty TNHH Thép Hòa Phát",
                MaxDebtDays = 30,
                ApprovalStatus = SupplierApprovalStatuses.Approved,
            });
            Db.ProjectInventories.Add(new ProjectInventory
            {
                ProjectCode = "DA-AUDIT-01",
                MaterialCode = "MAT-001",
                ActualImportQty = 50m,
            });
            Db.SaveChanges();
        }

        public async Task<(string PoCode, string NkCode, string XkCode)> SeedPoWithPendingImportAndExportAsync(
            string poCode, string nkCode, string xkCode)
        {
            var planCode = $"KH-{poCode}";
            var plan = new PurchasePlan
            {
                Code = planCode,
                ProjectCode = "DA-AUDIT-01",
                TargetScope = PurchaseTargetScopes.Project,
                Kind = PurchasePlanKinds.Plan,
                Status = PurchasePlanStatuses.Approved,
                Lines =
                [
                    new PurchasePlanLine
                    {
                        PlanCode = planCode,
                        LineNo = 1,
                        MaterialCode = "MAT-001",
                        ProductName = "Ống thép D50 Hòa Phát",
                        Unit = "Cây",
                        Quantity = 10m,
                        OrderedQty = 6m,
                        ProposalSupplierName = "Công ty TNHH Thép Hòa Phát",
                        PurchaseSupplierName = "Công ty TNHH Thép Hòa Phát",
                        SelectedSupplierName = "Công ty TNHH Thép Hòa Phát",
                        PurchaseStatus = PurchaseLineStatuses.Ordered,
                    }
                ]
            };
            Db.PurchasePlans.Add(plan);
            await Db.SaveChangesAsync();

            var order = new PurchaseOrder
            {
                Code = poCode,
                PlanCode = planCode,
                ProjectCode = "DA-AUDIT-01",
                TargetScope = PurchaseTargetScopes.Project,
                SupplierId = 1,
                SupplierNameSnapshot = "Công ty TNHH Thép Hòa Phát",
                OrderDate = new DateOnly(2026, 12, 17),
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.None,
                PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
                Items =
                [
                    new PurchaseOrderItem
                    {
                        PoCode = poCode,
                        PlanLineId = plan.Lines.First().Id,
                        MaterialCode = "MAT-001",
                        Sku = "MAT-001",
                        Name = "Ống thép D50 Hòa Phát",
                        Unit = "Cây",
                        Ordered = 6m,
                        PoPrice = 100_000m,
                    }
                ]
            };
            Db.PurchaseOrders.Add(order);

            Db.WarehouseTransactions.AddRange(
                new WarehouseTransaction
                {
                    Id = Guid.NewGuid(),
                    TicketCode = nkCode,
                    TransactionType = TransactionType.Import,
                    WarehouseId = WmsWarehouseIds.General,
                    ReferenceCode = poCode,
                    BeneficiaryProjectCode = "DA-AUDIT-01",
                    LinkedTicketCode = xkCode,
                    ApprovalStatus = ApprovalStatus.Pending,
                    WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Pending,
                    Items =
                    [
                        new WarehouseTransactionItem
                        {
                            TicketCode = nkCode,
                            MaterialCode = "MAT-001",
                            Quantity = 6m,
                            PlannedQuantity = 6m,
                            UnitPrice = 100_000m,
                        }
                    ]
                },
                new WarehouseTransaction
                {
                    Id = Guid.NewGuid(),
                    TicketCode = xkCode,
                    TransactionType = TransactionType.Export,
                    WarehouseId = WmsWarehouseIds.General,
                    ReferenceCode = poCode,
                    ProjectCode = "DA-AUDIT-01",
                    BeneficiaryProjectCode = "DA-AUDIT-01",
                    LinkedTicketCode = nkCode,
                    ApprovalStatus = ApprovalStatus.Pending,
                    WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Pending,
                    Items =
                    [
                        new WarehouseTransactionItem
                        {
                            TicketCode = xkCode,
                            MaterialCode = "MAT-001",
                            Quantity = 6m,
                            PlannedQuantity = 6m,
                            UnitPrice = 100_000m,
                        }
                    ]
                });
            await Db.SaveChangesAsync();
            return (poCode, nkCode, xkCode);
        }

        public async Task<string> SeedApprovedPoWithInstallmentAsync(string poCode)
        {
            Db.PurchaseOrders.Add(new PurchaseOrder
            {
                Code = poCode,
                PlanCode = $"KH-{poCode}",
                ProjectCode = "DA-AUDIT-01",
                OrderDate = new DateOnly(2026, 12, 17),
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                TotalAmount = 1_000_000m,
                PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
                SupplierId = 1,
                SupplierNameSnapshot = "Công ty TNHH Thép Hòa Phát",
                Installments =
                [
                    new PurchaseOrderInstallment
                    {
                        PoCode = poCode,
                        StageNumber = 1,
                        Percent = 100m,
                        Status = PurchaseOrderInstallmentStatuses.Open,
                        RequiredDocTypes = "[]",
                    }
                ]
            });
            await Db.SaveChangesAsync();
            return poCode;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class MutableAuditUser : ICurrentUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Email => "audit@namviet.vn";
        public string Name { get; private set; } = "Người dùng hệ thống";
        public string EmployeeCode => "NV-AUDIT";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles { get; private set; } = ["Warehouse_Keeper"];
        public IReadOnlyList<string> Permissions { get; private set; } = [];
        public bool IsAuthenticated => true;

        public void SetNonAdmin(string name, IReadOnlyList<string> roles, IReadOnlyList<string> permissions)
        {
            Name = name;
            Roles = roles;
            Permissions = permissions;
        }

        public void SetAdmin(string name = "Quản Trị Viên")
        {
            Name = name;
            Roles = [RolePermissionTemplates.AdminRole];
            Permissions = [.. PermissionCatalog.All];
        }

        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) =>
            IsInRole(RolePermissionTemplates.AdminRole) || Permissions.Contains(permission);
    }

    private sealed class NoOpActivityHubContext : IHubContext<ActivityHub>
    {
        public IHubClients Clients { get; } = new NoOpHubClients();
        public IGroupManager Groups => throw new NotImplementedException();

        private sealed class NoOpHubClients : IHubClients
        {
            private static readonly IClientProxy Proxy = new NoOpClientProxy();
            public IClientProxy All => Proxy;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
            public IClientProxy Client(string connectionId) => Proxy;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
            public IClientProxy Group(string groupName) => Proxy;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
            public IClientProxy User(string userId) => Proxy;
            public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
        }

        private sealed class NoOpClientProxy : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
                Task.CompletedTask;
        }
    }
}
