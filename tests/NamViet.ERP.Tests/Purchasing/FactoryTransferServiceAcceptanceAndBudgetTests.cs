using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class FactoryTransferServiceAcceptanceAndBudgetTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly IdentityDbContext _identityDb;
    private readonly InventoryDomainService _inventory;
    private readonly ProjectBudgetService _budget;
    private readonly StocktakeFreezeGuard _freezeGuard;
    private readonly TransferApplicationService _transfers;
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;
    private readonly PurchaseOrderReceiptService _receipts;
    private readonly ImportApplicationService _imports;
    private readonly PurchasingDashboardService _dashboard;
    private readonly AdminUser _admin = new();

    public FactoryTransferServiceAcceptanceAndBudgetTests()
    {
        var whOptions = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"part2-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(whOptions);

        var idOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"part2-id-{Guid.NewGuid():N}")
            .Options;
        _identityDb = new IdentityDbContext(idOptions);

        _inventory = new InventoryDomainService(_db);
        _budget = new ProjectBudgetService(_db, _inventory);
        _freezeGuard = new StocktakeFreezeGuard(_db);
        var activity = new FakeActivityEventWriter();
        var fileStorage = new FakeFileStorage();
        var warranties = new FakePurchaseWarrantyService();

        _transfers = new TransferApplicationService(_db, _inventory, _freezeGuard, _admin);
        _plans = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _admin,
            activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            _inventory);
        _orders = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            _plans,
            _admin,
            activity,
            fileStorage,
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator(),
            _inventory);
        _receipts = new PurchaseOrderReceiptService(_db, warranties);
        _imports = new ImportApplicationService(
            _db,
            _inventory,
            _budget,
            _freezeGuard,
            _admin,
            _receipts,
            new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(),
            fileStorage,
            activity);
        _dashboard = new PurchasingDashboardService(_db, _identityDb, _inventory);

        SeedBaseline();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Dispose();
        _identityDb.Dispose();
    }

    private void SeedBaseline()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-P2",
            ProjectName = "Dự án Part 2",
            ProjectType = ProjectType.Project,
            Status = ProjectStatus.Active,
            MaterialBudget = 10_000_000m,
        });

        _db.MaterialCategories.Add(new MaterialCategory
        {
            Id = 1,
            Code = "VT-PHU",
            Name = "Vật tư phụ",
            Level = 1,
        });

        _db.Materials.AddRange(
            new Material
            {
                MaterialCode = "VT-OCVIT",
                MaterialName = "Ốc vít M8 Inox",
                Unit = "Cái",
                CategoryId = 1,
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "VT-SON",
                MaterialName = "Sơn chống rỉ",
                Unit = "Kg",
                CategoryId = 1,
                IsActive = true,
            });

        _db.ServiceExpenseItems.AddRange(
            new ServiceExpenseItem
            {
                Id = 1,
                Code = "DV-LAPDAT",
                Name = "Dịch vụ lắp đặt hệ thống",
                Type = "service",
                Unit = "Gói",
                IsActive = true,
            },
            new ServiceExpenseItem
            {
                Id = 2,
                Code = "CP-VANCHUYEN",
                Name = "Chi phí vận chuyển",
                Type = "expense",
                Unit = "Chuyến",
                IsActive = true,
            });

        _db.Suppliers.Add(new Supplier
        {
            Id = 20,
            SupplierCode = "NCC-0020",
            SupplierName = "Công ty Dịch vụ & Cơ khí Alpha",
            ApprovalStatus = SupplierApprovalStatuses.Approved,
            IsBlacklisted = false,
            MaxDebtDays = 30,
        });

        _db.SaveChanges();
    }

    [Fact]
    public async Task ModeA_FactoryToProjectWarehouse_MovesStock_SnapshotsLatestPrice_UpdatesPlanLineAndQuota()
    {
        await SeedFactoryStockWithWac3Async("VT-OCVIT", qty: 100m, lot1Price: 2000m, lot2Price: 4000m);
        // Latest approved import price = 4000 (lot2)

        var planLine = await SeedApprovedProjectPlanLineAsync("DA-P2", "VT-OCVIT", qty: 60m);
        _db.ConsumableQuotas.Add(new ConsumableQuota
        {
            ProjectCode = "DA-P2",
            MaterialCode = "VT-OCVIT",
            QuotaQty = 80m,
            IssuedQty = 10m,
        });
        await _db.SaveChangesAsync();

        var created = await _transfers.CreateAsync(new CreateTransferDto(
            VoucherCode: "",
            Date: "02/12/2026",
            FromWarehouseId: WmsWarehouseIds.Factory,
            ToWarehouseId: "",
            Items:
            [
                new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít M8 Inox", 40m, "Cái",
                    ConstructionPhase: "Lắp đặt", PurchasePlanLineId: planLine.Id),
            ],
            Status: "pending",
            CreatedBy: "Admin",
            Note: "Xuất thẳng từ Kho vật tư phụ",
            Project: null,
            ToProject: "DA-P2",
            IsFactoryDirectIssue: true,
            ExportPurpose: FactoryExportPurposes.Manufacture));

        Assert.Equal("pending", created.Status);
        Assert.Equal("DA-P2", created.ToProject);
        Assert.True(created.IsFactoryDirectIssue);
        Assert.Equal(FactoryExportPurposes.Manufacture, created.ExportPurpose);

        var approved = await _transfers.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved!.Status);
        Assert.Equal(4000m, approved.Items[0].UnitPrice);
        Assert.Equal(160_000m, approved.Items[0].TotalAmount);
        Assert.Equal(160_000m, approved.TotalAmount);
        Assert.Equal(planLine.Id, approved.Items[0].PurchasePlanLineId);

        // wh-factory reduced 100 -> 60; Cách B (IsFactoryDirectIssue=true) skips ProjectInventories
        var factoryInv = await _db.WarehouseInventories
            .SingleAsync(i => i.WarehouseId == WmsWarehouseIds.Factory && i.MaterialCode == "VT-OCVIT");
        Assert.Equal(60m, factoryInv.Qty);

        var projInv = await _db.ProjectInventories
            .FirstOrDefaultAsync(pi => pi.ProjectCode == "DA-P2" && pi.MaterialCode == "VT-OCVIT");
        Assert.Null(projInv);

        // PlanLine updated: FactoryIssuedQty = 40, RemainingOrderableQty = 20
        var refreshedLine = await _db.PurchasePlanLines.SingleAsync(l => l.Id == planLine.Id);
        Assert.Equal(40m, refreshedLine.FactoryIssuedQty);
        Assert.Equal(20m, refreshedLine.RemainingOrderableQty);

        // ConsumableQuota incremented 10 -> 50
        var quota = await _db.ConsumableQuotas
            .SingleAsync(q => q.ProjectCode == "DA-P2" && q.MaterialCode == "VT-OCVIT");
        Assert.Equal(50m, quota.IssuedQty);

        // Issue remaining 20 -> full fulfillment updates PurchaseStatus to Delivered
        var created2 = await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít M8 Inox", 20m, "Cái", PurchasePlanLineId: planLine.Id)],
            "approved", "Admin", "Cấp phần còn lại", null, "DA-P2", IsFactoryDirectIssue: false, ExportPurpose: FactoryExportPurposes.Manufacture));
        Assert.Equal("approved", created2.Status);

        refreshedLine = await _db.PurchasePlanLines.SingleAsync(l => l.Id == planLine.Id);
        Assert.Equal(60m, refreshedLine.FactoryIssuedQty);
        Assert.Equal(0m, refreshedLine.RemainingOrderableQty);
        Assert.Equal(PurchaseLineStatuses.Delivered, refreshedLine.PurchaseStatus);
    }

    [Fact]
    public async Task ModeA_BlocksInsufficientFactoryStock_ZeroLatestPrice_FrozenProject_AndOverPlanLineRemaining()
    {
        await _inventory.EnsureFactoryWarehouseAsync();
        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.Factory, MaterialCode = "VT-OCVIT", Qty = 10m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.Factory, MaterialCode = "VT-SON", Qty = 50m });
        // VT-OCVIT has latest import price > 0; VT-SON has NO import lot (price = 0)
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-F-1",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            Items = [new WarehouseTransactionItem { TicketCode = "NK-F-1", MaterialCode = "VT-OCVIT", Quantity = 10m, UnitPrice = 1500m }],
        });
        await _db.SaveChangesAsync();

        // 1. Insufficient stock (need 15, available 10)
        var pendingTooMuch = await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít", 15m, "Cái")],
            "pending", "Admin", "", null, "DA-P2", ExportPurpose: FactoryExportPurposes.Manufacture));
        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.ApproveAsync(pendingTooMuch.Id));

        // 2. Zero price on VT-SON
        var pendingNoWac = await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-SON", "VT-SON", "Sơn", 5m, "Kg")],
            "pending", "Admin", "", null, "DA-P2", ExportPurpose: FactoryExportPurposes.Manufacture));
        var wacEx = await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.ApproveAsync(pendingNoWac.Id));
        Assert.Contains("chưa có đơn giá nhập Kho vật tư phụ", wacEx.Message);

        // 3. Over plan line remaining
        var planLine = await SeedApprovedProjectPlanLineAsync("DA-P2", "VT-OCVIT", qty: 4m);
        var pendingOverLine = await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít", 6m, "Cái", PurchasePlanLineId: planLine.Id)],
            "pending", "Admin", "", null, "DA-P2", ExportPurpose: FactoryExportPurposes.Manufacture));
        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.ApproveAsync(pendingOverLine.Id));

        // 4. Stocktake freeze on target project
        _db.Stocktakes.Add(new Stocktake
        {
            Id = "KK-01",
            VoucherCode = "KK-01",
            WarehouseId = "DA-P2",
            WarehouseName = "Dự án Part 2",
            Status = "pending",
            IsFrozen = true,
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<StocktakeFreezeConflictException>(() => _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít", 2m, "Cái")],
            "pending", "Admin", "", null, "DA-P2", ExportPurpose: FactoryExportPurposes.Manufacture)));
    }

    [Fact]
    public async Task ModeB_FactoryDirectIssue_SucceedsForFactory_RejectsGeneral_AndSyncsProjectBudget()
    {
        await SeedFactoryStockWithWac3Async("VT-SON", qty: 50m, lot1Price: 80_000m, lot2Price: 100_000m);

        // General warehouse MUST still reject IsFactoryDirectIssue = true
        await _inventory.EnsureGeneralWarehouseAsync();
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.General,
            MaterialCode = "VT-SON",
            Qty = 50m,
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.General, "",
            [new TransferItemDto("VT-SON", "VT-SON", "Sơn chống rỉ", 10m, "Kg")],
            "pending", "Admin", "Không cho xuất thẳng từ Kho tồn", null, "DA-P2",
            IsFactoryDirectIssue: true, ExportPurpose: null)));

        // Factory -> Project (Cách B) creates & approves with IsFactoryDirectIssue = true and skips ProjectInventory
        var created = await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-SON", "VT-SON", "Sơn chống rỉ", 10m, "Kg")],
            "approved", "Admin", "Xuất thẳng công trường", null, "DA-P2",
            IsFactoryDirectIssue: true, ExportPurpose: FactoryExportPurposes.Installation));
        Assert.True(created.IsFactoryDirectIssue);
        Assert.Equal(100_000m, created.Items.Single().UnitPrice);
        Assert.Null(await _db.ProjectInventories.FirstOrDefaultAsync(pi => pi.ProjectCode == "DA-P2" && pi.MaterialCode == "VT-SON"));

        var breakdown = await _budget.GetProjectCostBreakdownAsync("DA-P2");
        Assert.Equal(1_000_000m, breakdown.FactoryIssuedValue);
        Assert.Equal(1_000_000m, breakdown.TotalActualCost);
    }

    [Fact]
    public async Task ModeC_ProjectToFactoryReturn_DeductsProject_AddsFactory_AndReducesProjectCost()
    {
        await SeedFactoryStockWithWac3Async("VT-OCVIT", qty: 100m, lot1Price: 5000m, lot2Price: 5000m);

        // Project has 40 in ProjectInventory (historical Mode A / project import) + Factory issue 40 (cost = 200,000)
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-P2",
            MaterialCode = "VT-OCVIT",
            ActualImportQty = 40m,
        });
        await _db.SaveChangesAsync();

        await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít M8 Inox", 40m, "Cái")],
            "approved", "Admin", "Xuất kho DA", null, "DA-P2", IsFactoryDirectIssue: true, ExportPurpose: FactoryExportPurposes.Manufacture));

        // Now return 15 from DA-P2 to wh-factory (Mode C)
        var returnPending = await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", "DA-P2", WmsWarehouseIds.Factory,
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít M8 Inox", 15m, "Cái")],
            "pending", "Admin", "Trả dư về Nhà máy", "DA-P2", null));

        var returnApproved = await _transfers.ApproveAsync(returnPending.Id);
        Assert.NotNull(returnApproved);
        Assert.Equal(WmsWarehouseIds.Factory, returnApproved!.ToWarehouseId);
        Assert.Equal(5000m, returnApproved.Items[0].UnitPrice);
        Assert.Equal(75_000m, returnApproved.TotalAmount);

        var projInv = await _db.ProjectInventories
            .SingleAsync(pi => pi.ProjectCode == "DA-P2" && pi.MaterialCode == "VT-OCVIT");
        Assert.Equal(25m, projInv.ActualInventoryQty);

        var factoryInv = await _db.WarehouseInventories
            .SingleAsync(i => i.WarehouseId == WmsWarehouseIds.Factory && i.MaterialCode == "VT-OCVIT");
        Assert.Equal(75m, factoryInv.Qty); // 100 - 40 + 15

        // General warehouse untouched
        Assert.Empty(await _db.WarehouseInventories.Where(i => i.WarehouseId == WmsWarehouseIds.General).ToListAsync());

        var breakdown = await _budget.GetProjectCostBreakdownAsync("DA-P2");
        Assert.Equal(200_000m, breakdown.FactoryIssuedValue);
        Assert.Equal(75_000m, breakdown.FactoryReturnedValue);
        Assert.Equal(125_000m, breakdown.TotalActualCost);

        var factorySummary = await _dashboard.GetFactorySummaryAsync();
        Assert.Equal(125_000m, factorySummary.TotalAllocatedToProjectsValue);
    }

    [Fact]
    public async Task FactoryEndpoints_StockAndProjectPlanLines_ReturnEnrichedDataAndRespectPriceMasking()
    {
        await SeedFactoryStockWithWac3Async("VT-OCVIT", qty: 50m, lot1Price: 2000m, lot2Price: 4000m); // latest = 4000
        var planLine = await SeedApprovedProjectPlanLineAsync("DA-P2", "VT-OCVIT", qty: 30m);

        var adminCtrl = CreateFactoryController(canViewPrices: true);
        var stockOk = Assert.IsType<OkObjectResult>((await adminCtrl.Stock(CancellationToken.None)).Result);
        var stockItems = Assert.IsType<List<FactoryStockItemDto>>(stockOk.Value);
        var ocVit = Assert.Single(stockItems);
        Assert.Equal(50m, ocVit.ActualQty);
        Assert.Equal(50m, ocVit.AvailableQty);
        Assert.Equal(4000m, ocVit.LatestPrice);
        Assert.Equal(200_000m, ocVit.TotalValue);

        var linesOk = Assert.IsType<OkObjectResult>((await adminCtrl.ProjectPlanLines("DA-P2", ct: CancellationToken.None)).Result);
        var planLines = Assert.IsType<List<FactoryProjectPlanLineDto>>(linesOk.Value);
        var lineDto = Assert.Single(planLines);
        Assert.Equal(planLine.Id, lineDto.PlanLineId);
        Assert.Equal(30m, lineDto.RemainingOrderableQty);
        Assert.Equal(50m, lineDto.FactoryAvailableQty);
        Assert.Equal(4000m, lineDto.FactoryLatestPrice);

        var keeperCtrl = CreateFactoryController(canViewPrices: false);
        var maskedStockOk = Assert.IsType<OkObjectResult>((await keeperCtrl.Stock(CancellationToken.None)).Result);
        var maskedStock = Assert.IsType<List<FactoryStockItemDto>>(maskedStockOk.Value);
        Assert.Equal(0m, maskedStock.Single().LatestPrice);
        Assert.Equal(0m, maskedStock.Single().TotalValue);
    }

    [Fact]
    public async Task AcceptServicesAsync_HandlesPureServiceAndMixedPo_AndValidatesRules()
    {
        // Pure Service/Expense PO
        var servicePo = await CreateAndPlacePoAsync(
        [
            new CreatePurchasePlanLineRequest(
                MaterialCode: "DV-LAPDAT",
                LineType: PurchasePlanLineTypes.Service,
                Quantity: 2m,
                SelectedSupplierName: "Công ty Dịch vụ & Cơ khí Alpha",
                SelectedUnitPrice: 1_000_000m),
        ]);

        var serviceLine = Assert.Single(servicePo.Lines);
        Assert.Equal(PurchasePlanLineTypes.Service, serviceLine.LineType);
        Assert.Equal(PurchaseOrderDeliveryStatuses.None, servicePo.DeliveryStatus);

        // Partial acceptance (1 of 2) -> DeliveryStatus = partial
        var partial = await _orders.AcceptServicesAsync(servicePo.Code, new AcceptServicesRequest(
            [new AcceptServiceLineRequest(serviceLine.Id, 1m)],
            "Nghiệm thu giai đoạn 1"));
        Assert.NotNull(partial);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Partial, partial!.DeliveryStatus);
        Assert.Equal(1m, partial.Lines.Single().AcceptedServiceQty);
        Assert.Equal("Nghiệm thu giai đoạn 1", partial.Lines.Single().ServiceAcceptanceNote);
        Assert.Equal(_admin.Name, partial.Lines.Single().ServiceAcceptedByName);
        Assert.NotNull(partial.Lines.Single().ServiceAcceptedAt);

        // Full acceptance (2 of 2) -> DeliveryStatus = complete
        var complete = await _orders.AcceptServicesAsync(servicePo.Code, new AcceptServicesRequest(
            [new AcceptServiceLineRequest(serviceLine.Id, 2m)],
            "Nghiệm thu hoàn tất"));
        Assert.Equal(PurchaseOrderDeliveryStatuses.Complete, complete!.DeliveryStatus);

        var servicePlan = await _plans.GetByCodeAsync(servicePo.PlanCode);
        Assert.Equal(2m, servicePlan!.Lines.Single().ReceivedQty);

        // Mixed PO (1 Material + 1 Expense)
        var mixedPo = await CreateAndPlacePoAsync(
        [
            new CreatePurchasePlanLineRequest(
                MaterialCode: "VT-OCVIT",
                LineType: PurchasePlanLineTypes.Material,
                Quantity: 10m,
                SelectedSupplierName: "Công ty Dịch vụ & Cơ khí Alpha",
                SelectedUnitPrice: 5000m),
            new CreatePurchasePlanLineRequest(
                MaterialCode: "CP-VANCHUYEN",
                LineType: PurchasePlanLineTypes.Expense,
                Quantity: 1m,
                SelectedSupplierName: "Công ty Dịch vụ & Cơ khí Alpha",
                SelectedUnitPrice: 500_000m),
        ]);

        var matPoLine = mixedPo.Lines.Single(l => l.LineType == PurchasePlanLineTypes.Material);
        var expPoLine = mixedPo.Lines.Single(l => l.LineType == PurchasePlanLineTypes.Expense);

        // Reject accepting material line or qty > Ordered
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.AcceptServicesAsync(mixedPo.Code, new AcceptServicesRequest(
                [new AcceptServiceLineRequest(matPoLine.Id, 10m)])));
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.AcceptServicesAsync(mixedPo.Code, new AcceptServicesRequest(
                [new AcceptServiceLineRequest(expPoLine.Id, 2m)])));

        // Import material completely -> PO must still be Partial because expense line is not accepted
        var importDraft = await _imports.CreateDraftFromPurchaseOrderAsync(mixedPo.Code);
        await _imports.SubmitAsync(importDraft.VoucherCode);
        await _imports.UpdateReceiptEvaluationAsync(importDraft.VoucherCode, "Đủ");
        await _imports.UploadAttachmentAsync(importDraft.VoucherCode, "photo", "p.jpg", "image/jpeg", new MemoryStream([1, 2]));
        await _imports.UploadAttachmentAsync(importDraft.VoucherCode, "document", "d.pdf", "application/pdf", new MemoryStream([3, 4]));
        await _imports.ApproveAsync(importDraft.VoucherCode);

        var afterMatImport = await _orders.GetByCodeAsync(mixedPo.Code);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Partial, afterMatImport!.DeliveryStatus);

        // Now accept expense line -> PO transitions to Complete
        var afterBoth = await _orders.AcceptServicesAsync(mixedPo.Code, new AcceptServicesRequest(
            [new AcceptServiceLineRequest(expPoLine.Id, 1m)],
            "Đã bàn giao vận chuyển"));
        Assert.Equal(PurchaseOrderDeliveryStatuses.Complete, afterBoth!.DeliveryStatus);
    }

    [Fact]
    public async Task ProjectBudgetService_GetProjectCostBreakdown_CombinesAll4SourcesWithoutDoubleCountingServiceAndPaid()
    {
        // 1. Direct Material Import = 300,000 (100 * 3000) + ProjectInventory balance
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-P2",
            MaterialCode = "VT-OCVIT",
            ActualImportQty = 100m,
        });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-DIRECT-1",
            TransactionType = TransactionType.Import,
            WarehouseId = "DA-P2",
            BeneficiaryProjectCode = "DA-P2",
            IsDirectProcurement = false,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            Items = [new WarehouseTransactionItem { TicketCode = "NK-DIRECT-1", MaterialCode = "VT-OCVIT", Quantity = 100m, UnitPrice = 3000m }],
        });
        await _db.SaveChangesAsync();

        // 2. Factory Issue (200,000) minus Factory Return (50,000) -> net 150,000
        await SeedFactoryStockWithWac3Async("VT-OCVIT", qty: 100m, lot1Price: 5000m, lot2Price: 5000m);
        await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít", 40m, "Cái")],
            "approved", "Admin", "", null, "DA-P2", IsFactoryDirectIssue: false, ExportPurpose: FactoryExportPurposes.Manufacture));
        await _transfers.CreateAsync(new CreateTransferDto(
            "", "02/12/2026", "DA-P2", WmsWarehouseIds.Factory,
            [new TransferItemDto("VT-OCVIT", "VT-OCVIT", "Ốc vít", 10m, "Cái")],
            "approved", "Admin", "", "DA-P2", null));

        // 3. Service PO (Total = 1,000,000): accepted 50% (500,000), paid 80% (800,000) -> max = 800,000 (NOT 1,300,000!)
        var svcPo1 = await CreateAndPlacePoAsync(
        [
            new CreatePurchasePlanLineRequest(
                MaterialCode: "DV-LAPDAT",
                LineType: PurchasePlanLineTypes.Service,
                Quantity: 1m,
                SelectedSupplierName: "Công ty Dịch vụ & Cơ khí Alpha",
                SelectedUnitPrice: 1_000_000m),
        ]);
        await _orders.AcceptServicesAsync(svcPo1.Code, new AcceptServicesRequest(
            [new AcceptServiceLineRequest(svcPo1.Lines.Single().Id, 0.5m)]));
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-S1",
            PoCode = svcPo1.Code,
            StageNumber = 1,
            PreVatAmount = 800_000m,
            Amount = 880_000m, // includes VAT; PreVatAmount = 800,000 -> 80% of 1,000,000
            Status = PurchasePaymentStatuses.Paid,
        });
        await _db.SaveChangesAsync();

        // 4. Service PO 2 (Total = 500,000): accepted 100% (500,000), paid 100% (500,000) -> max = 500,000 (NOT 1,000,000!)
        var svcPo2 = await CreateAndPlacePoAsync(
        [
            new CreatePurchasePlanLineRequest(
                MaterialCode: "CP-VANCHUYEN",
                LineType: PurchasePlanLineTypes.Expense,
                Quantity: 1m,
                SelectedSupplierName: "Công ty Dịch vụ & Cơ khí Alpha",
                SelectedUnitPrice: 500_000m),
        ]);
        await _orders.AcceptServicesAsync(svcPo2.Code, new AcceptServicesRequest(
            [new AcceptServiceLineRequest(svcPo2.Lines.Single().Id, 1m)]));
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-S2",
            PoCode = svcPo2.Code,
            StageNumber = 1,
            PreVatAmount = 500_000m,
            Amount = 500_000m,
            Status = PurchasePaymentStatuses.Paid,
        });
        await _db.SaveChangesAsync();

        var projectsController = new ProjectsController(
            _db,
            _inventory,
            _budget,
            new CreateProjectValidator(),
            new UpdateProjectValidator(),
            _admin);

        var ok = Assert.IsType<OkObjectResult>((await projectsController.GetCostBreakdown("DA-P2", CancellationToken.None)).Result);
        var breakdown = Assert.IsType<ProjectCostBreakdownDto>(ok.Value);

        Assert.Equal("DA-P2", breakdown.ProjectCode);
        Assert.Equal(300_000m, breakdown.DirectMaterialImportValue);
        Assert.Equal(200_000m, breakdown.FactoryIssuedValue);
        Assert.Equal(50_000m, breakdown.FactoryReturnedValue);
        Assert.Equal(1_300_000m, breakdown.ServiceExpenseValue); // 800k + 500k
        Assert.Equal(1_750_000m, breakdown.TotalActualCost); // 300k + 200k - 50k + 1,300k
        Assert.Equal(10_000_000m, breakdown.MaterialBudget);
        Assert.Equal(8_250_000m, breakdown.RemainingBudget);

        // GetApprovedImportValueAsync must align with TotalActualCost
        Assert.Equal(1_750_000m, await _budget.GetApprovedImportValueAsync("DA-P2"));
    }

    private async Task SeedFactoryStockWithWac3Async(
        string materialCode, decimal qty, decimal lot1Price, decimal lot2Price)
    {
        await _inventory.EnsureFactoryWarehouseAsync();
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = materialCode,
            Qty = qty,
        });

        var half = qty / 2m;
        var t0 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var code1 = $"NK-SEED-{Guid.NewGuid():N}"[..16];
        var code2 = $"NK-SEED-{Guid.NewGuid():N}"[..16];

        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = code1,
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = t0,
                CreatedAt = t0,
                Items = [new WarehouseTransactionItem { TicketCode = code1, MaterialCode = materialCode, Quantity = half, UnitPrice = lot1Price }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = code2,
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = t0.AddHours(1),
                CreatedAt = t0.AddHours(1),
                Items = [new WarehouseTransactionItem { TicketCode = code2, MaterialCode = materialCode, Quantity = qty - half, UnitPrice = lot2Price }],
            });
        await _db.SaveChangesAsync();
    }

    private async Task<PurchasePlanLineDto> SeedApprovedProjectPlanLineAsync(
        string projectCode, string materialCode, decimal qty)
    {
        var plan = await _plans.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: projectCode,
            Note: "KHMH dự án",
            Kind: PurchasePlanKinds.Plan,
            Lines: [new CreatePurchasePlanLineRequest(MaterialCode: materialCode, Quantity: qty)],
            TargetScope: PurchaseTargetScopes.Project));
        await _plans.SubmitAsync(plan.Code);
        await _plans.ApproveL1Async(plan.Code);
        var approved = await _plans.ApproveL2Async(plan.Code);
        return approved!.Lines.Single();
    }

    private async Task<PurchaseOrderDetailDto> CreateAndPlacePoAsync(
        List<CreatePurchasePlanLineRequest> lines)
    {
        var plan = await _plans.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: "DA-P2",
            Note: "KHMH PO",
            Kind: PurchasePlanKinds.Plan,
            Lines: lines,
            TargetScope: PurchaseTargetScopes.Project));
        await _plans.SubmitAsync(plan.Code);
        await _plans.ApproveL1Async(plan.Code);
        var approvedPlan = await _plans.ApproveL2Async(plan.Code);

        var poLines = approvedPlan!.Lines
            .Select(l => new CreatePurchaseOrderLineRequest(
                l.Id,
                l.Quantity,
                l.SelectedUnitPrice ?? 0m,
                null,
                null))
            .ToList();

        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: approvedPlan.Code,
            SupplierId: 20,
            OrderDate: new DateOnly(2026, 12, 2),
            Note: "PO Part 2",
            Lines: poLines,
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));

        await _orders.ApproveAsync(po.Code);
        return (await _orders.PlaceAsync(po.Code))!;
    }

    private FactoryPurchasingController CreateFactoryController(bool canViewPrices)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Role, canViewPrices ? RolePermissionTemplates.AdminRole : RolePermissionTemplates.WarehouseRole),
        };
        if (canViewPrices)
            claims.Add(new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission));

        return new FactoryPurchasingController(_dashboard)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
                },
            },
        };
    }

    private sealed class AdminUser : ICurrentUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Email => "admin@namviet.vn";
        public string Name => "Admin Part2";
        public string EmployeeCode => "NV-P2";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles => [RolePermissionTemplates.AdminRole];
        public IReadOnlyList<string> Permissions => [PriceVisibility.Permission];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) => true;
    }
}
