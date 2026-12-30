using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Wms;

public class AdminUnapproveWmsTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly MutableUser _user = new();
    private readonly InventoryDomainService _inventory;
    private readonly StocktakeFreezeGuard _freeze;
    private readonly PurchaseWarrantyService _warranties;
    private readonly PurchaseOrderReceiptService _poReceipt;
    private readonly PurchaseDefectApplicationService _defects;
    private readonly ImportApplicationService _imports;
    private readonly ExportApplicationService _exports;
    private readonly TransferApplicationService _transfers;
    private readonly ExportReturnApplicationService _exportReturns;
    private readonly StocktakeApplicationService _stocktakes;
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;

    public AdminUnapproveWmsTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"admin-unapprove-wms-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);

        _inventory = new InventoryDomainService(_db);
        _freeze = new StocktakeFreezeGuard(_db);
        var activity = new FakeActivityEventWriter();
        var fileStorage = new FakeFileStorage();

        _warranties = new PurchaseWarrantyService(_db, _user);
        _poReceipt = new PurchaseOrderReceiptService(_db, _warranties);
        _defects = new PurchaseDefectApplicationService(_db, _user, fileStorage, _inventory);
        _plans = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), _user, activity,
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator(), _inventory);
        _orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), _plans, _user, activity, fileStorage,
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator(), _inventory);

        _imports = new ImportApplicationService(
            _db, _inventory, new FakeProjectBudgetService(), _freeze, _user,
            _poReceipt, _defects, new FakeSupplierDeliveryEvaluationService(),
            fileStorage, activity);
        _exports = new ExportApplicationService(
            _db, _inventory, _freeze, _user, new FakeWmsCatalogQueryService(), _imports);
        _transfers = new TransferApplicationService(_db, _inventory, _freeze, _user);
        _exportReturns = new ExportReturnApplicationService(_db, _inventory, _freeze, _user, fileStorage);
        _stocktakes = new StocktakeApplicationService(_db, _inventory);

        Seed();
    }

    public void Dispose() => _db.Dispose();

    private void Seed()
    {
        _db.WmsWarehouses.AddRange(
            new WmsWarehouse
            {
                Id = WmsWarehouseIds.General,
                Code = "KHO-TONG",
                Name = "Kho tổng",
                Group = "Kho tổng",
                Status = "active",
            },
            new WmsWarehouse
            {
                Id = WmsWarehouseIds.Factory,
                Code = "KHO-NHA-MAY",
                Name = "Kho Nhà máy",
                Group = "Kho nhà máy",
                Status = "active",
            });
        _db.WmsSettings.AddRange(
            new WmsSetting { Key = WmsSettingsKeys.GeneralWarehouseId, Value = WmsWarehouseIds.General },
            new WmsSetting { Key = WmsSettingsKeys.FactoryWarehouseId, Value = WmsWarehouseIds.Factory });

        _db.Projects.AddRange(
            new Project
            {
                ProjectCode = "DA-1",
                ProjectName = "Dự án 1",
                PmName = "PM",
                StartDate = new DateOnly(2026, 1, 1),
                Status = ProjectStatus.Active,
            },
            new Project
            {
                ProjectCode = "DA-2",
                ProjectName = "Dự án 2",
                PmName = "PM",
                StartDate = new DateOnly(2026, 1, 1),
                Status = ProjectStatus.Active,
            });
        _db.Materials.Add(new Material
        {
            MaterialCode = "MAT-001",
            MaterialName = "Vật tư test",
            CategoryId = 1,
            Unit = "Cái",
            IsActive = true,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-0001",
            SupplierName = "NCC Alpha",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.SaveChanges();
    }

    private async Task SeedImportEvidenceAsync(string importId)
    {
        await _imports.UpdateReceiptEvaluationAsync(importId, "Đạt yêu cầu");
        await using var photo = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]);
        await _imports.UploadAttachmentAsync(importId, "photo", "photo.jpg", "image/jpeg", photo);
        await using var doc = new MemoryStream([0x25, 0x50, 0x44, 0x46]);
        await _imports.UploadAttachmentAsync(importId, "document", "doc.pdf", "application/pdf", doc);
    }

    private async Task<PurchasePlanDetailDto> SeedApprovedPlanAsync(decimal qty = 10m)
    {
        var created = await _plans.CreateAsync(new CreatePurchasePlanRequest("DA-1", "Test"));
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "MAT-001",
            ProductName = "Vật tư test",
            Unit = "Cái",
            Quantity = qty,
            ProposalSupplierName = "NCC Alpha",
            SelectedSupplierName = "NCC Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 1000m,
            BudgetAmount = 1000m * qty,
        });
        _plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await _plans.SubmitAsync(plan.Code);
        await _plans.ApproveL1Async(plan.Code);
        return (await _plans.ApproveL2Async(plan.Code))!;
    }

    private async Task<(PurchasePlanDetailDto Plan, PurchaseOrderDetailDto Order)> SeedPlacedPoAsync(
        decimal qty = 10m, int warrantyMonths = 12)
    {
        var approvedPlan = await SeedApprovedPlanAsync(qty);
        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            approvedPlan.Code, 1, null, null,
            [new CreatePurchaseOrderLineRequest(approvedPlan.Lines[0].Id, qty, 1000m, null, null, warrantyMonths, "delivery")],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));
        await _orders.ApproveAsync(po.Code);
        var placedPo = (await _orders.PlaceAsync(po.Code))!;
        return (approvedPlan, placedPo);
    }

    private static CreateImportDto MakeImportDto(
        decimal qty,
        string? project = "DA-1",
        string warehouseId = "",
        bool isDirect = false,
        bool issueFromGeneral = false,
        string status = "pending") =>
        new(
            VoucherCode: "",
            Date: "01/04/2026",
            Supplier: "NCC Alpha",
            ReferenceCode: "PO-NONE",
            TotalValue: qty * 1000m,
            Status: status,
            WarehouseApproval: "pending",
            ApprovedBy: "",
            WarehouseKeeper: "",
            Items: [new ImportItemDto("MAT-001", "MAT-001", "Vật tư test", qty, "Cái", 1000m)],
            CreatedBy: null,
            Note: "",
            WarehouseId: warehouseId,
            IsDirectProcurement: isDirect,
            Project: project,
            IssueFromGeneralWarehouse: issueFromGeneral);

    private static CreateExportDto MakeExportDto(decimal qty, string status = "pending", string project = "DA-1") =>
        new(
            VoucherCode: "",
            Date: "01/04/2026",
            SoCode: "",
            Customer: "KH",
            WarehouseId: "",
            Items: [new ExportItemDto("MAT-001", "MAT-001", "Vật tư test", qty, "Cái")],
            Status: status,
            CreatedBy: null,
            Note: "",
            Project: project);

    private static CreateTransferDto MakeTransferDto(
        decimal qty,
        string fromWh,
        string toWh,
        string? project,
        string? toProject,
        int? planLineId = null,
        bool isFactoryDirect = false,
        string? exportPurpose = null) =>
        new(
            VoucherCode: "",
            Date: "01/04/2026",
            FromWarehouseId: fromWh,
            ToWarehouseId: toWh,
            Items: [new TransferItemDto("MAT-001", "MAT-001", "Vật tư test", qty, "Cái", PurchasePlanLineId: planLineId)],
            Status: "pending",
            CreatedBy: null,
            Note: "",
            Project: project,
            ToProject: toProject,
            IsFactoryDirectIssue: isFactoryDirect,
            ExportPurpose: exportPurpose);

    private static CreateExportReturnDto MakeExportReturnDto(string sourceExportId, decimal qty, string project = "DA-1") =>
        new(
            VoucherCode: "",
            Date: "02/04/2026",
            SourceExportId: sourceExportId,
            Items: [new ExportReturnItemDto("MAT-001", "MAT-001", "Vật tư test", qty, "Cái")],
            Status: "pending",
            CreatedBy: null,
            Note: "Trả vật tư",
            Project: project);

    // ---------- 1. Import ----------

    [Fact]
    public async Task Import_Unapprove_ProjectImport_ReversesStock_RemovesWarrantyWithoutClaims_AndReconcilesPo()
    {
        var (_, po) = await SeedPlacedPoAsync(qty: 10m, warrantyMonths: 12);
        var imp = await _imports.CreateDraftFromPurchaseOrderAsync(po.Code);
        await _imports.SubmitAsync(imp.Id);
        await SeedImportEvidenceAsync(imp.Id);
        await _imports.ApproveAsync(imp.Id);

        Assert.Equal(10m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
        Assert.Single(await _db.PurchaseWarranties.ToListAsync());
        var poAfterApprove = await _db.PurchaseOrders.Include(o => o.Items).FirstAsync(o => o.Code == po.Code);
        Assert.Equal(10m, poAfterApprove.Items.Single().Received);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Complete, poAfterApprove.DeliveryStatus);

        var unapproved = await _imports.UnapproveAsync(imp.Id);

        Assert.NotNull(unapproved);
        Assert.Equal("pending", unapproved!.Status);
        Assert.Equal("pending", unapproved.WarehouseApproval);
        Assert.Equal("", unapproved.ApprovedBy);

        var inv = await _db.ProjectInventories.AsNoTracking()
            .FirstAsync(pi => pi.ProjectCode == "DA-1" && pi.MaterialCode == "MAT-001");
        Assert.Equal(0m, inv.ActualImportQty);
        Assert.Equal(10m, inv.PlannedImportQty);

        Assert.Empty(await _db.PurchaseWarranties.ToListAsync());

        var poAfterUnapprove = await _db.PurchaseOrders.Include(o => o.Items).FirstAsync(o => o.Code == po.Code);
        Assert.Equal(0m, poAfterUnapprove.Items.Single().Received);
        Assert.Equal(PurchaseOrderDeliveryStatuses.None, poAfterUnapprove.DeliveryStatus);
    }

    [Fact]
    public async Task Import_Unapprove_ProjectImport_Blocked_WhenStockAlreadyExported()
    {
        var imp = await _imports.CreateAsync(MakeImportDto(10m));
        await SeedImportEvidenceAsync(imp.Id);
        await _imports.ApproveAsync(imp.Id);

        var exp = await _exports.CreateAsync(MakeExportDto(4m, status: "approved"));
        Assert.Equal("approved", exp.Status);

        await Assert.ThrowsAsync<DomainRuleException>(() => _imports.UnapproveAsync(imp.Id));
        Assert.Equal(6m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
    }

    [Fact]
    public async Task Import_Unapprove_DirectProcurementFromGeneralWarehouse_ReversesAllAndRevertsLinkedExport()
    {
        // Historical IssueFromGeneralWarehouse=true approved voucher seeded directly
        // (new IssueFromGeneralWarehouse=true creation is rejected in favor of Kho ton -> Kho du an transfer).
        var impId = Guid.NewGuid();
        const string impCode = "NK-HIST-GEN-1";
        const string expCode = "XK-HIST-GEN-1";
        var approvedAt = DateTime.UtcNow;

        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.General,
            MaterialCode = "MAT-001",
            Qty = 15m,
        });
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 5m,
            ActualExportQty = 5m,
        });
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = impId,
                TicketCode = impCode,
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                BeneficiaryProjectCode = "DA-1",
                IsDirectProcurement = true,
                LinkedTicketCode = expCode,
                ApprovalStatus = ApprovalStatus.Approved,
                WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Approved,
                ApprovedAt = approvedAt,
                CreatedById = _user.Id,
                CreatedByName = _user.Name,
                Items = [new WarehouseTransactionItem { TicketCode = impCode, MaterialCode = "MAT-001", Quantity = 5m, UnitPrice = 1000m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = expCode,
                TransactionType = TransactionType.Export,
                WarehouseId = "DA-1",
                ProjectCode = "DA-1",
                LinkedTicketCode = impCode,
                ApprovalStatus = ApprovalStatus.Approved,
                WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Approved,
                ApprovedAt = approvedAt,
                CreatedById = _user.Id,
                CreatedByName = _user.Name,
                Items = [new WarehouseTransactionItem { TicketCode = expCode, MaterialCode = "MAT-001", Quantity = 5m, UnitPrice = 1000m }],
            });
        await _db.SaveChangesAsync();

        var unapproved = await _imports.UnapproveAsync(impId.ToString());
        Assert.Equal("pending", unapproved!.Status);

        var whAfterUnapprove = await _db.WarehouseInventories.AsNoTracking()
            .FirstAsync(w => w.WarehouseId == WmsWarehouseIds.General && w.MaterialCode == "MAT-001");
        Assert.Equal(20m, whAfterUnapprove.Qty);

        var linkedExportAfter = await _db.WarehouseTransactions.AsNoTracking().FirstAsync(t => t.TicketCode == expCode);
        Assert.Equal(ApprovalStatus.Pending, linkedExportAfter.ApprovalStatus);
        Assert.Null(linkedExportAfter.ApprovedAt);

        var inv = await _db.ProjectInventories.AsNoTracking()
            .FirstAsync(pi => pi.ProjectCode == "DA-1" && pi.MaterialCode == "MAT-001");
        Assert.Equal(0m, inv.ActualImportQty);
        Assert.Equal(0m, inv.ActualExportQty);
    }

    [Fact]
    public async Task Import_Unapprove_FactoryImport_ReversesFactoryWarehouseStock()
    {
        var imp = await _imports.CreateAsync(MakeImportDto(10m, project: null, warehouseId: WmsWarehouseIds.Factory));
        await SeedImportEvidenceAsync(imp.Id);
        await _imports.ApproveAsync(imp.Id);

        Assert.Equal(10m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));

        var unapproved = await _imports.UnapproveAsync(imp.Id);
        Assert.Equal("pending", unapproved!.Status);
        Assert.Equal(0m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
    }

    [Fact]
    public async Task Import_Unapprove_PreservesWarrantyWithClaims()
    {
        var (_, po) = await SeedPlacedPoAsync(qty: 10m, warrantyMonths: 12);
        var imp = await _imports.CreateDraftFromPurchaseOrderAsync(po.Code);
        await _imports.SubmitAsync(imp.Id);
        await SeedImportEvidenceAsync(imp.Id);
        await _imports.ApproveAsync(imp.Id);

        var warranty = await _db.PurchaseWarranties.FirstAsync();
        await _warranties.CreateClaimAsync(warranty.Id, new CreatePurchaseWarrantyClaimRequest("warranty", "Lỗi kỹ thuật"));

        await _imports.UnapproveAsync(imp.Id);

        var preserved = await _db.PurchaseWarranties.FirstOrDefaultAsync(w => w.Id == warranty.Id);
        Assert.NotNull(preserved);
    }

    [Fact]
    public async Task Import_Unapprove_Blocked_WhenProjectFrozen()
    {
        var imp = await _imports.CreateAsync(MakeImportDto(10m));
        await SeedImportEvidenceAsync(imp.Id);
        await _imports.ApproveAsync(imp.Id);

        _db.Stocktakes.Add(new Stocktake
        {
            Id = "ST-FREEZE",
            VoucherCode = "KK-FREEZE",
            Status = "pending",
            WarehouseId = "DA-1",
            IsFrozen = true,
            VoucherDate = new DateOnly(2026, 4, 2),
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<StocktakeFreezeConflictException>(() => _imports.UnapproveAsync(imp.Id));
    }

    [Fact]
    public async Task Import_Delete_Pending_AllowedForAdmin_ReleasesPlannedInventoryAndPoAvailability()
    {
        var (_, po) = await SeedPlacedPoAsync(qty: 10m);
        var imp = await _imports.CreateDraftFromPurchaseOrderAsync(po.Code);
        await _imports.SubmitAsync(imp.Id);

        var previewWhilePending = await _poReceipt.PreviewImportFromPoAsync(po.Code);
        Assert.Equal(10m, previewWhilePending.Lines.Single().ReservedPending);
        Assert.Equal(0m, previewWhilePending.Lines.Single().Available);
        var invWhilePending = await _db.ProjectInventories.AsNoTracking()
            .FirstAsync(pi => pi.ProjectCode == "DA-1" && pi.MaterialCode == "MAT-001");
        Assert.Equal(10m, invWhilePending.PlannedImportQty);

        var access = new ProjectWarehouseAccessService(_db, _user);
        var ctrl = new ImportsController(
            _imports, null!, null!, null!, new FakeFileStorage(), access, _db, _user)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var res = await ctrl.Delete(imp.Id, CancellationToken.None);
        Assert.IsType<NoContentResult>(res);

        Assert.Null(await _imports.GetByIdAsync(imp.Id));
        var invAfterDelete = await _db.ProjectInventories.AsNoTracking()
            .FirstAsync(pi => pi.ProjectCode == "DA-1" && pi.MaterialCode == "MAT-001");
        Assert.Equal(0m, invAfterDelete.PlannedImportQty);

        var previewAfterDelete = await _poReceipt.PreviewImportFromPoAsync(po.Code);
        Assert.Equal(0m, previewAfterDelete.Lines.Single().ReservedPending);
        Assert.Equal(10m, previewAfterDelete.Lines.Single().Available);
    }

    [Fact]
    public async Task Import_Delete_Pending_BlockedForNonAdmin()
    {
        var imp = await _imports.CreateAsync(MakeImportDto(10m, status: "pending"));

        _user.SetNonAdmin("wms.imports.create", ProjectWarehouseAccessService.OperateAllProjectsPermission);
        var access = new ProjectWarehouseAccessService(_db, _user);
        var ctrl = new ImportsController(
            _imports, null!, null!, null!, new FakeFileStorage(), access, _db, _user)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var res = await ctrl.Delete(imp.Id, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(res);
        Assert.NotNull(await _imports.GetByIdAsync(imp.Id));
    }

    [Fact]
    public async Task Import_Delete_PendingDirect_BlockedWhenLinkedExportApproved_OtherwiseRemovesBoth()
    {
        var imp = await _imports.CreateAsync(MakeImportDto(6m, isDirect: true, status: "pending"));
        var linkedExport = await _db.WarehouseTransactions
            .FirstAsync(x => x.TransactionType == TransactionType.Export && x.TicketCode == imp.LinkedTicketCode);
        linkedExport.ApprovalStatus = ApprovalStatus.Approved;
        await _db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DomainRuleException>(
            () => _imports.DeleteAsync(imp.Id, allowPendingForAdmin: true, CancellationToken.None));
        Assert.Contains("xuất thẳng liên kết đã được duyệt", ex.Message);

        linkedExport.ApprovalStatus = ApprovalStatus.Pending;
        await _db.SaveChangesAsync();

        var deleted = await _imports.DeleteAsync(imp.Id, allowPendingForAdmin: true, CancellationToken.None);
        Assert.True(deleted);
        Assert.Null(await _imports.GetByIdAsync(imp.Id));
        Assert.False(await _db.WarehouseTransactions.AnyAsync(x => x.TicketCode == linkedExport.TicketCode));
    }

    [Fact]
    public async Task Import_Unapprove_Pending_RevertsToDraft_DeletesUnapprovedLinkedExport_AndReleasesPo()
    {
        var (_, po) = await SeedPlacedPoAsync(qty: 10m);
        var imp = await _imports.CreateDraftFromPurchaseOrderAsync(
            po.Code, new CreateImportFromPoRequest(IsDirectProcurement: true));
        await _imports.SubmitAsync(imp.Id);

        var submitted = await _imports.GetByIdAsync(imp.Id);
        Assert.Equal("pending", submitted!.Status);
        Assert.False(string.IsNullOrWhiteSpace(submitted.LinkedTicketCode));
        Assert.Equal(0m, (await _poReceipt.PreviewImportFromPoAsync(po.Code)).Lines.Single().Available);

        var reverted = await _imports.UnapproveAsync(imp.Id);
        Assert.NotNull(reverted);
        Assert.Equal("draft", reverted!.Status);
        Assert.Equal("pending", reverted.WarehouseApproval);
        Assert.Null(reverted.LinkedTicketCode);
        Assert.False(await _db.WarehouseTransactions.AnyAsync(x => x.TicketCode == submitted.LinkedTicketCode));
        Assert.Equal(10m, (await _poReceipt.PreviewImportFromPoAsync(po.Code)).Lines.Single().Available);
    }

    // ---------- 2. Export ----------

    [Fact]
    public async Task Export_Unapprove_ReversesActualExportAndRestoresPlannedExport()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 10m,
        });
        await _db.SaveChangesAsync();

        var exp = await _exports.CreateAsync(MakeExportDto(4m));
        await _exports.ApproveAsync(exp.Id);

        var unapproved = await _exports.UnapproveAsync(exp.Id);
        Assert.Equal("pending", unapproved!.Status);

        var inv = await _db.ProjectInventories.AsNoTracking()
            .FirstAsync(pi => pi.ProjectCode == "DA-1" && pi.MaterialCode == "MAT-001");
        Assert.Equal(0m, inv.ActualExportQty);
        Assert.Equal(4m, inv.PlannedExportQty);
    }

    [Fact]
    public async Task Export_Unapprove_Blocked_WhenNonRejectedExportReturnExists()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 10m,
        });
        await _db.SaveChangesAsync();

        var exp = await _exports.CreateAsync(MakeExportDto(6m));
        await _exports.ApproveAsync(exp.Id);

        await _exportReturns.CreateAsync(MakeExportReturnDto(exp.Id, 2m));

        await Assert.ThrowsAsync<DomainRuleException>(() => _exports.UnapproveAsync(exp.Id));
    }

    // ---------- 3. Transfer ----------

    [Fact]
    public async Task Transfer_Unapprove_FactoryToProjectWarehouse_ReversesStockPlanLineAndQuota()
    {
        var plan = await SeedApprovedPlanAsync(qty: 10m);
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "MAT-001",
            Qty = 20m,
        });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-FAC-WAC",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
            Items = [new WarehouseTransactionItem { TicketCode = "NK-FAC-WAC", MaterialCode = "MAT-001", Quantity = 20m, UnitPrice = 500m }],
        });
        _db.ConsumableQuotas.Add(new ConsumableQuota
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            QuotaQty = 10m,
            IssuedQty = 0m,
        });
        await _db.SaveChangesAsync();

        var tr = await _transfers.CreateAsync(MakeTransferDto(6m, WmsWarehouseIds.Factory, "", null, "DA-1", plan.Lines[0].Id, true, FactoryExportPurposes.Manufacture));
        Assert.True(tr.IsFactoryDirectIssue);
        await _transfers.ApproveAsync(tr.Id);

        Assert.Equal(14m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
        Assert.Equal(0m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
        Assert.Equal(6m, (await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id)).FactoryIssuedQty);
        Assert.Equal(6m, (await _db.ConsumableQuotas.AsNoTracking().FirstAsync(q => q.ProjectCode == "DA-1")).IssuedQty);

        var unapproved = await _transfers.UnapproveAsync(tr.Id);
        Assert.Equal("pending", unapproved!.Status);

        Assert.Equal(20m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
        Assert.Equal(0m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
        Assert.Equal(0m, (await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id)).FactoryIssuedQty);
        Assert.Equal(0m, (await _db.ConsumableQuotas.AsNoTracking().FirstAsync(q => q.ProjectCode == "DA-1")).IssuedQty);
    }

    [Fact]
    public async Task Transfer_Unapprove_HistoricalFactoryModeA_ReversesProjectInventoryToo()
    {
        var plan = await SeedApprovedPlanAsync(qty: 10m);
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "MAT-001",
            Qty = 14m,
        });
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 6m,
        });
        var planLineEntity = await _db.PurchasePlanLines.FirstAsync(l => l.Id == plan.Lines[0].Id);
        planLineEntity.FactoryIssuedQty = 6m;
        var trId = Guid.NewGuid();
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = trId,
            TicketCode = "KC-HIST-MODA",
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.Factory,
            ToWarehouseId = "DA-1",
            BeneficiaryProjectCode = "DA-1",
            IsFactoryDirectIssue = false,
            ExportPurpose = FactoryExportPurposes.Manufacture,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
            Items = [new WarehouseTransactionItem { TicketCode = "KC-HIST-MODA", MaterialCode = "MAT-001", Quantity = 6m, UnitPrice = 500m, PurchasePlanLineId = plan.Lines[0].Id }],
        });
        await _db.SaveChangesAsync();

        var unapproved = await _transfers.UnapproveAsync(trId.ToString());
        Assert.Equal("pending", unapproved!.Status);
        Assert.Equal(20m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
        Assert.Equal(0m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
        Assert.Equal(0m, (await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id)).FactoryIssuedQty);
    }

    [Fact]
    public async Task Transfer_Unapprove_CrossProject_ReversesBothProjectsAndBlocksIfTargetConsumed()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 10m,
        });
        await _db.SaveChangesAsync();

        var tr = await _transfers.CreateAsync(MakeTransferDto(5m, "", "", "DA-1", "DA-2"));
        await _transfers.ApproveAsync(tr.Id);

        Assert.Equal(5m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
        Assert.Equal(5m, await _inventory.GetProjectAvailableQtyAsync("DA-2", "MAT-001"));

        var unapproved = await _transfers.UnapproveAsync(tr.Id);
        Assert.Equal("pending", unapproved!.Status);
        Assert.Equal(5m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
        Assert.Equal(0m, await _inventory.GetProjectAvailableQtyAsync("DA-2", "MAT-001"));

        var da1Inv = await _db.ProjectInventories.AsNoTracking().FirstAsync(p => p.ProjectCode == "DA-1");
        Assert.Equal(0m, da1Inv.ActualExportQty);
        Assert.Equal(5m, da1Inv.PlannedExportQty);
    }

    [Fact]
    public async Task Transfer_Unapprove_FactoryToProjectDirectIssue_ReversesFactoryPlanLineAndQuotaWithoutTouchingProjectInventory()
    {
        var plan = await SeedApprovedPlanAsync(qty: 10m);
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "MAT-001",
            Qty = 16m,
        });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-FAC-WAC-DI",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
            Items = [new WarehouseTransactionItem { TicketCode = "NK-FAC-WAC-DI", MaterialCode = "MAT-001", Quantity = 20m, UnitPrice = 500m }],
        });
        _db.ConsumableQuotas.Add(new ConsumableQuota
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            QuotaQty = 10m,
            IssuedQty = 4m,
        });
        var planLineEntity = await _db.PurchasePlanLines.FirstAsync(l => l.Id == plan.Lines[0].Id);
        planLineEntity.FactoryIssuedQty = 4m;

        // Seed historical IsFactoryDirectIssue=true transfer directly to verify backwards-compatible unapprove
        var trId = Guid.NewGuid();
        const string trCode = "KC-HIST-FAC-DIR";
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = trId,
            TicketCode = trCode,
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.Factory,
            ToWarehouseId = "DA-1",
            BeneficiaryProjectCode = "DA-1",
            IsFactoryDirectIssue = true,
            ExportPurpose = FactoryExportPurposes.Manufacture,
            ApprovalStatus = ApprovalStatus.Approved,
            WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
            Items = [new WarehouseTransactionItem { TicketCode = trCode, MaterialCode = "MAT-001", Quantity = 4m, UnitPrice = 500m, PurchasePlanLineId = plan.Lines[0].Id }],
        });
        await _db.SaveChangesAsync();

        Assert.Equal(16m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
        Assert.Equal(0m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));

        var unapproved = await _transfers.UnapproveAsync(trId.ToString());
        Assert.Equal("pending", unapproved!.Status);
        Assert.Equal(20m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
        Assert.Equal(0m, (await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id)).FactoryIssuedQty);
        Assert.Equal(0m, (await _db.ConsumableQuotas.AsNoTracking().FirstAsync(q => q.ProjectCode == "DA-1")).IssuedQty);
    }

    [Fact]
    public async Task Transfer_Unapprove_ProjectToFactory_And_ProjectToGeneral_ReversesAndGuardsNegative()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 10m,
        });
        await _db.SaveChangesAsync();

        var trFactory = await _transfers.CreateAsync(MakeTransferDto(3m, "", WmsWarehouseIds.Factory, "DA-1", null));
        await _transfers.ApproveAsync(trFactory.Id);
        Assert.Equal(3m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
        Assert.Equal(7m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));

        await _transfers.UnapproveAsync(trFactory.Id);
        Assert.Equal(0m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "MAT-001"));
        Assert.Equal(7m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));

        var trGeneral = await _transfers.CreateAsync(MakeTransferDto(2m, "", WmsWarehouseIds.General, "DA-1", null));
        await _transfers.ApproveAsync(trGeneral.Id);
        Assert.Equal(2m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.General, "MAT-001"));

        await _transfers.UnapproveAsync(trGeneral.Id);
        Assert.Equal(0m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.General, "MAT-001"));
    }

    // ---------- 4. ExportReturn ----------

    [Fact]
    public async Task ExportReturn_Unapprove_ReversesActualExportAndRestoresPlannedImport()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 10m,
        });
        await _db.SaveChangesAsync();

        var exp = await _exports.CreateAsync(MakeExportDto(8m));
        await _exports.ApproveAsync(exp.Id);

        var ret = await _exportReturns.CreateAsync(MakeExportReturnDto(exp.Id, 3m));
        await _exportReturns.ApproveAsync(ret.Id);

        var invAfterApprove = await _db.ProjectInventories.AsNoTracking().FirstAsync(p => p.ProjectCode == "DA-1");
        Assert.Equal(5m, invAfterApprove.ActualExportQty);
        Assert.Equal(0m, invAfterApprove.PlannedImportQty);

        var unapproved = await _exportReturns.UnapproveAsync(ret.Id);
        Assert.Equal("pending", unapproved!.Status);

        var invAfterUnapprove = await _db.ProjectInventories.AsNoTracking().FirstAsync(p => p.ProjectCode == "DA-1");
        Assert.Equal(8m, invAfterUnapprove.ActualExportQty);
        Assert.Equal(3m, invAfterUnapprove.PlannedImportQty);
    }

    // ---------- 5. Stocktake ----------

    [Fact]
    public async Task Stocktake_Unapprove_ReversesDiffAdjustment_AndSetsPending()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 10m,
        });
        _db.Stocktakes.Add(new Stocktake
        {
            Id = "st-1",
            VoucherCode = "KK-0001",
            VoucherDate = new DateOnly(2026, 4, 1),
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
            Status = "pending",
            WarehouseId = "DA-1",
            WarehouseName = "Dự án 1",
            Condition = "counting",
            Items =
            [
                new StocktakeItem
                {
                    StocktakeId = "st-1",
                    MaterialCode = "MAT-001",
                    Sku = "MAT-001",
                    Name = "Vật tư test",
                    SystemQty = 10m,
                    ActualQty = 13m,
                    Diff = 3m,
                }
            ],
        });
        await _db.SaveChangesAsync();

        await _stocktakes.ApproveAsync("st-1");
        Assert.Equal(13m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));

        var unapproved = await _stocktakes.UnapproveAsync("st-1");
        Assert.NotNull(unapproved);
        Assert.Equal("pending", unapproved!.Status);
        Assert.Equal(10m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));
    }

    // ---------- 6. PurchaseDefect ----------

    [Fact]
    public async Task PurchaseDefect_Unapprove_PoDefect_ReversesPoDefectedAndPlanLineDefectQty()
    {
        var (plan, po) = await SeedPlacedPoAsync(qty: 10m);
        var poItemId = (await _db.PurchaseOrderItems.FirstAsync(i => i.PoCode == po.Code)).Id;

        var defect = await _defects.CreateFromPoAsync(po.Code, new CreateDefectFromPoRequest(
            [new CreateDefectFromPoLineRequest(poItemId, 3m, "Móp méo")],
            "Lỗi sản xuất"));
        await using var photo = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]);
        await _defects.UploadAttachmentAsync(defect.TicketCode, "photo", "err.jpg", "image/jpeg", photo);
        await _defects.SubmitAsync(defect.TicketCode);
        await _defects.ApproveAsync(defect.TicketCode);

        Assert.Equal(3m, (await _db.PurchaseOrderItems.AsNoTracking().FirstAsync(i => i.Id == poItemId)).Defected);
        Assert.Equal(3m, (await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id)).DefectQty);

        var unapproved = await _defects.UnapproveAsync(defect.TicketCode);
        Assert.NotNull(unapproved);
        Assert.Equal(PurchaseDefectStatuses.Pending, unapproved!.Status);
        Assert.Null(unapproved.ApprovedByName);
        Assert.Null(unapproved.ApprovedAt);

        Assert.Equal(0m, (await _db.PurchaseOrderItems.AsNoTracking().FirstAsync(i => i.Id == poItemId)).Defected);
        Assert.Equal(0m, (await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id)).DefectQty);
        var orderAfter = await _db.PurchaseOrders.AsNoTracking().FirstAsync(o => o.Code == po.Code);
        Assert.Equal(PurchaseOrderDeliveryStatuses.None, orderAfter.DeliveryStatus);
    }

    [Fact]
    public async Task PurchaseDefect_Unapprove_StockDefect_ReversesProjectActualExport()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-1",
            MaterialCode = "MAT-001",
            ActualImportQty = 10m,
        });
        await _db.SaveChangesAsync();

        var defect = await _defects.CreateFromStockAsync(new CreateDefectFromStockRequest(
            "DA-1",
            [new CreateDefectFromStockLineRequest("MAT-001", 4m, "Rỉ sét")],
            "Hư hỏng kho"));
        await using var photo = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]);
        await _defects.UploadAttachmentAsync(defect.TicketCode, "photo", "err.jpg", "image/jpeg", photo);
        await _defects.SubmitAsync(defect.TicketCode);
        await _defects.ApproveAsync(defect.TicketCode);

        Assert.Equal(6m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001"));

        var unapproved = await _defects.UnapproveAsync(defect.TicketCode);
        Assert.Equal(PurchaseDefectStatuses.Pending, unapproved!.Status);
        var inv = await _db.ProjectInventories.AsNoTracking()
            .FirstAsync(pi => pi.ProjectCode == "DA-1" && pi.MaterialCode == "MAT-001");
        Assert.Equal(0m, inv.ActualExportQty);
        Assert.Equal(10m, inv.ActualInventoryQty);
        Assert.Equal(10m, await _inventory.GetProjectAvailableQtyAsync("DA-1", "MAT-001", defect.TicketCode));
    }

    // ---------- 7. Non-Admin Controller Forbid Checks ----------

    [Fact]
    public async Task AllWmsUnapproveControllers_ReturnForbid_ForNonAdmin()
    {
        _user.SetNonAdmin();
        var access = new ProjectWarehouseAccessService(_db, _user);
        var http = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var importsCtrl = new ImportsController(
            _imports, null!, null!, null!, new FakeFileStorage(), access, _db, _user)
        { ControllerContext = http };
        Assert.IsType<ForbidResult>((await importsCtrl.Unapprove("any", CancellationToken.None)).Result);

        var exportsCtrl = new ExportsController(
            _exports, null!, null!, access, _db, _user)
        { ControllerContext = http };
        Assert.IsType<ForbidResult>((await exportsCtrl.Unapprove("any", CancellationToken.None)).Result);

        var transfersCtrl = new TransfersController(
            _transfers, null!, null!, access, _db, _user)
        { ControllerContext = http };
        Assert.IsType<ForbidResult>((await transfersCtrl.Unapprove("any", CancellationToken.None)).Result);

        var returnsCtrl = new ExportReturnsController(
            _exportReturns, null!, new FakeFileStorage(), access, _user)
        { ControllerContext = http };
        Assert.IsType<ForbidResult>((await returnsCtrl.Unapprove("any", CancellationToken.None)).Result);

        var stocktakesCtrl = new StocktakesController(_db, _user, access, _stocktakes)
        { ControllerContext = http };
        Assert.IsType<ForbidResult>((await stocktakesCtrl.Unapprove("any", CancellationToken.None)).Result);

        var defectsCtrl = new DefectsController(_defects, new FakeFileStorage(), _user)
        { ControllerContext = http };
        Assert.IsType<ForbidResult>((await defectsCtrl.Unapprove("any", CancellationToken.None)).Result);
    }

    [Fact]
    public async Task ImportsAndExportsUnapproveControllers_Allow_NonAdmin_WithUnapprovePermission_AndForbid_WithoutIt()
    {
        var access = new ProjectWarehouseAccessService(_db, _user);
        var http = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var importsCtrl = new ImportsController(
            _imports, null!, null!, null!, new FakeFileStorage(), access, _db, _user)
        { ControllerContext = http };
        var exportsCtrl = new ExportsController(
            _exports, null!, null!, access, _db, _user)
        { ControllerContext = http };

        _user.SetNonAdmin(["wms.imports.approve", "wms.exports.approve"]);
        Assert.IsType<ForbidResult>((await importsCtrl.Unapprove("missing-id", CancellationToken.None)).Result);
        Assert.IsType<ForbidResult>((await exportsCtrl.Unapprove("missing-id", CancellationToken.None)).Result);

        _user.SetNonAdmin(["wms.imports.unapprove"]);
        Assert.IsType<NotFoundResult>((await importsCtrl.Unapprove("missing-id", CancellationToken.None)).Result);
        Assert.IsType<ForbidResult>((await exportsCtrl.Unapprove("missing-id", CancellationToken.None)).Result);

        _user.SetNonAdmin(["wms.exports.unapprove"]);
        Assert.IsType<ForbidResult>((await importsCtrl.Unapprove("missing-id", CancellationToken.None)).Result);
        Assert.IsType<NotFoundResult>((await exportsCtrl.Unapprove("missing-id", CancellationToken.None)).Result);
    }

    [Fact]
    public async Task ImportApplicationService_DuplicateMaterialLines_ProjectAndFactoryImports_SumOntoSingleInventoryRow()
    {
        const string dupCode = "PK-BDA-SKF-UCF 212";
        _db.Materials.Add(new Material
        {
            MaterialCode = dupCode,
            MaterialName = "Gối đỡ SKF UCF 212",
            CategoryId = 1,
            Unit = "Cái",
            IsActive = true,
        });
        await _db.SaveChangesAsync();

        var projectImport = await _imports.CreateAsync(new CreateImportDto(
            VoucherCode: "",
            Date: "01/04/2026",
            Supplier: "NCC Alpha",
            ReferenceCode: "PO-DUP-01",
            TotalValue: 10_000m,
            Status: "draft",
            WarehouseApproval: "pending",
            ApprovedBy: "",
            WarehouseKeeper: "",
            Items:
            [
                new ImportItemDto(dupCode, dupCode, "Gối đỡ SKF UCF 212", 2m, "Cái", 1000m),
                new ImportItemDto(dupCode, dupCode, "Gối đỡ SKF UCF 212", 8m, "Cái", 1000m),
            ],
            CreatedBy: null,
            Note: "",
            WarehouseId: "",
            IsDirectProcurement: false,
            Project: "DA-1",
            IssueFromGeneralWarehouse: false), CancellationToken.None);

        var submittedProj = await _imports.SubmitAsync(projectImport.Id, CancellationToken.None);
        Assert.NotNull(submittedProj);
        await SeedImportEvidenceAsync(projectImport.Id);
        var approvedProj = await _imports.ApproveAsync(projectImport.Id, null, CancellationToken.None);
        Assert.NotNull(approvedProj);
        Assert.Equal("approved", approvedProj.Status);

        var projRows = await _db.ProjectInventories
            .Where(pi => pi.ProjectCode == "DA-1" && pi.MaterialCode == dupCode)
            .ToListAsync();
        var projRow = Assert.Single(projRows);
        Assert.Equal(0m, projRow.PlannedImportQty);
        Assert.Equal(10m, projRow.ActualImportQty);

        var factoryImport = await _imports.CreateAsync(new CreateImportDto(
            VoucherCode: "",
            Date: "01/04/2026",
            Supplier: "NCC Alpha",
            ReferenceCode: "PO-DUP-02",
            TotalValue: 10_000m,
            Status: "draft",
            WarehouseApproval: "pending",
            ApprovedBy: "",
            WarehouseKeeper: "",
            Items:
            [
                new ImportItemDto(dupCode, dupCode, "Gối đỡ SKF UCF 212", 2m, "Cái", 1000m),
                new ImportItemDto(dupCode, dupCode, "Gối đỡ SKF UCF 212", 8m, "Cái", 1000m),
            ],
            CreatedBy: null,
            Note: "",
            WarehouseId: WmsWarehouseIds.Factory,
            IsDirectProcurement: false,
            Project: null,
            IssueFromGeneralWarehouse: false), CancellationToken.None);

        var submittedFac = await _imports.SubmitAsync(factoryImport.Id, CancellationToken.None);
        Assert.NotNull(submittedFac);
        await SeedImportEvidenceAsync(factoryImport.Id);
        var approvedFac = await _imports.ApproveAsync(factoryImport.Id, null, CancellationToken.None);
        Assert.NotNull(approvedFac);
        Assert.Equal("approved", approvedFac.Status);

        var facRows = await _db.WarehouseInventories
            .Where(i => i.WarehouseId == WmsWarehouseIds.Factory && i.MaterialCode == dupCode)
            .ToListAsync();
        var facRow = Assert.Single(facRows);
        Assert.Equal(10m, facRow.Qty);
    }

    private sealed class MutableUser : ICurrentUser
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Email => "test@namviet.vn";
        public string Name { get; set; } = "Admin User";
        public string EmployeeCode => "NV-01";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles { get; private set; } = [RolePermissionTemplates.AdminRole];
        public IReadOnlyList<string> Permissions { get; private set; } = [.. PermissionCatalog.All];
        public bool IsAuthenticated => true;

        public void SetNonAdmin(params string[] permissions)
        {
            Roles = ["WarehouseKeeper"];
            Permissions = permissions;
        }

        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) =>
            IsInRole(RolePermissionTemplates.AdminRole) || Permissions.Contains(permission);
    }
}
