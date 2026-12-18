using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Controllers.Wms;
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

public class FactoryWarehouseAndPurchasingTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly IdentityDbContext _identityDb;
    private readonly InventoryDomainService _inventory;
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;
    private readonly PurchaseOrderReceiptService _receipts;
    private readonly ImportApplicationService _imports;
    private readonly PurchasingDashboardService _dashboard;
    private readonly AdminCurrentUser _adminUser = new();

    public FactoryWarehouseAndPurchasingTests()
    {
        var whOptions = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"factory-wh-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(whOptions);

        var idOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"factory-id-{Guid.NewGuid():N}")
            .Options;
        _identityDb = new IdentityDbContext(idOptions);

        _inventory = new InventoryDomainService(_db);
        var activity = new FakeActivityEventWriter();
        var fileStorage = new FakeFileStorage();
        var warranties = new FakePurchaseWarrantyService();

        _plans = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _adminUser,
            activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            _inventory);

        _orders = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            _plans,
            _adminUser,
            activity,
            fileStorage,
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator(),
            _inventory);

        _receipts = new PurchaseOrderReceiptService(_db, warranties);

        _imports = new ImportApplicationService(
            _db,
            _inventory,
            new ProjectBudgetService(_db),
            new StocktakeFreezeGuard(_db),
            _adminUser,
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
            ProjectCode = "DA-01",
            ProjectName = "Dự án Nhà máy Số 1",
            ProjectType = ProjectType.Project,
            Status = ProjectStatus.Active,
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
                MaterialCode = "VT-BULONG",
                MaterialName = "Bulong M10x50 Inox 304",
                Unit = "Cái",
                CategoryId = 1,
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "VT-QUEHAN",
                MaterialName = "Que hàn 3.2mm",
                Unit = "Kg",
                CategoryId = 1,
                IsActive = true,
            });

        _db.Suppliers.Add(new Supplier
        {
            Id = 10,
            SupplierCode = "NCC-0010",
            SupplierName = "Công ty Cơ khí Nam Việt",
            ApprovalStatus = SupplierApprovalStatuses.Approved,
            IsBlacklisted = false,
            MaxDebtDays = 30,
        });

        _db.SaveChanges();
    }

    [Fact]
    public async Task EnsureFactoryWarehouseAsync_CreatesWhFactoryWithExpectedMetadata()
    {
        var id = await _inventory.GetFactoryWarehouseIdAsync();
        Assert.Equal(WmsWarehouseIds.Factory, id);

        await _inventory.EnsureFactoryWarehouseAsync();
        await _inventory.EnsureFactoryWarehouseAsync(); // idempotent

        var wh = await _db.WmsWarehouses.SingleAsync(w => w.Id == WmsWarehouseIds.Factory);
        Assert.Equal("KHO-NHA-MAY", wh.Code);
        Assert.Equal("Kho Nhà máy (Vật tư phụ)", wh.Name);
        Assert.Equal("Kho nhà máy", wh.Group);
        Assert.Equal("active", wh.Status);
    }

    [Fact]
    public async Task ApplyApprovedImportAsync_FactoryWarehouse_AddsFactoryStockOnly_AndRejectsGeneralWithoutProject()
    {
        var factoryImport = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-NM-0001",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            BeneficiaryProjectCode = null,
            ProjectCode = null,
            IsDirectProcurement = false,
            ApprovalStatus = ApprovalStatus.Approved,
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-NM-0001",
                    MaterialCode = "VT-BULONG",
                    Quantity = 150m,
                    UnitPrice = 5000m,
                },
            ],
        };

        await _inventory.ApplyApprovedImportAsync(factoryImport);
        await _db.SaveChangesAsync();

        var factoryInv = await _db.WarehouseInventories
            .SingleAsync(i => i.WarehouseId == WmsWarehouseIds.Factory && i.MaterialCode == "VT-BULONG");
        Assert.Equal(150m, factoryInv.Qty);
        Assert.Empty(await _db.ProjectInventories.ToListAsync());
        Assert.Empty(await _db.WarehouseInventories.Where(i => i.WarehouseId == WmsWarehouseIds.General).ToListAsync());

        var generalNoProject = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-ERR-0001",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            BeneficiaryProjectCode = null,
            ProjectCode = null,
            IsDirectProcurement = false,
            ApprovalStatus = ApprovalStatus.Approved,
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-ERR-0001",
                    MaterialCode = "VT-BULONG",
                    Quantity = 10m,
                    UnitPrice = 5000m,
                },
            ],
        };

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            _inventory.ApplyApprovedImportAsync(generalNoProject));
        Assert.Equal("Phiếu nhập phải gắn kho dự án. Nhập kho không cộng tồn kho trung tâm.", ex.Message);
    }

    [Fact]
    public async Task GetFactoryWac3LotsAsync_Handles0_1_2_3_And4Lots_OnlyAveragingTop3MostRecent()
    {
        // 0 lots -> 0
        Assert.Equal(0m, await _inventory.GetFactoryWac3LotsAsync("VT-BULONG"));

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await SeedApprovedFactoryImportAsync("NK-LOT-1", "VT-BULONG", 100m, 1000m, t0.AddDays(1));
        Assert.Equal(1000m, await _inventory.GetFactoryWac3LotsAsync("VT-BULONG"));

        // 2 lots: (100*1000 + 200*1300) / 300 = 360000 / 300 = 1200
        await SeedApprovedFactoryImportAsync("NK-LOT-2", "VT-BULONG", 200m, 1300m, t0.AddDays(2));
        Assert.Equal(1200m, await _inventory.GetFactoryWac3LotsAsync("VT-BULONG"));

        // 3 lots: (100*1000 + 200*1300 + 100*1600) / 400 = 520000 / 400 = 1300
        await SeedApprovedFactoryImportAsync("NK-LOT-3", "VT-BULONG", 100m, 1600m, t0.AddDays(3));
        Assert.Equal(1300m, await _inventory.GetFactoryWac3LotsAsync("VT-BULONG"));

        // 4th newer lot (200 * 2000) -> Lot 1 (100*1000) MUST drop out!
        // Top 3 = Lot 2 (200*1300) + Lot 3 (100*1600) + Lot 4 (200*2000)
        //       = (260000 + 160000 + 400000) / 500 = 820000 / 500 = 1640
        await SeedApprovedFactoryImportAsync("NK-LOT-4", "VT-BULONG", 200m, 2000m, t0.AddDays(4));

        // Noise that MUST be ignored: unapproved, zero-price, general warehouse, direct procurement
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-PEND-NOISE",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Pending,
                ApprovedAt = t0.AddDays(10),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-PEND-NOISE", MaterialCode = "VT-BULONG", Quantity = 500m, UnitPrice = 9999m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-ZERO-NOISE",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = t0.AddDays(10),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-ZERO-NOISE", MaterialCode = "VT-BULONG", Quantity = 500m, UnitPrice = 0m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-GEN-NOISE",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                BeneficiaryProjectCode = "DA-01",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = t0.AddDays(10),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-NOISE", MaterialCode = "VT-BULONG", Quantity = 500m, UnitPrice = 9999m }],
            });
        await _db.SaveChangesAsync();

        var wac3 = await _inventory.GetFactoryWac3LotsAsync("VT-BULONG");
        Assert.Equal(1640m, wac3);

        var batch = await _inventory.GetFactoryWac3LotsBatchAsync(["VT-BULONG", "VT-QUEHAN"]);
        Assert.Equal(1640m, batch["VT-BULONG"]);
        Assert.False(batch.ContainsKey("VT-QUEHAN"));
    }

    [Fact]
    public async Task FactoryPurchasePlanAndOrder_GenerateNmPrefixes_FilterByTargetScope_AndInheritMetadata()
    {
        // Project plan must still require ProjectCode
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _plans.CreateAsync(new CreatePurchasePlanRequest(
                ProjectCode: null,
                Note: "Thiếu dự án",
                Kind: PurchasePlanKinds.Plan,
                Lines: [new CreatePurchasePlanLineRequest(MaterialCode: "VT-BULONG", Quantity: 10m)],
                TargetScope: PurchaseTargetScopes.Project)));

        // Project plan gets KHMH-0001
        var projectPlan = await _plans.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: "DA-01",
            Note: "KHMH dự án",
            Kind: PurchasePlanKinds.Plan,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "VT-BULONG",
                    Quantity: 50m,
                    SelectedSupplierName: "Công ty Cơ khí Nam Việt",
                    SelectedUnitPrice: 5000m,
                    SelectedAmount: 250000m),
            ],
            TargetScope: PurchaseTargetScopes.Project));
        Assert.Equal("KHMH-0001", projectPlan.Code);
        Assert.Equal(PurchaseTargetScopes.Project, projectPlan.TargetScope);
        Assert.Null(projectPlan.TargetWarehouseId);

        // Factory plan gets KHMH-NM-0001 and adhoc gets MHPS-NM-0001
        var factoryPlan = await _plans.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: null,
            Note: "Mua vật tư phụ nhà máy",
            Kind: PurchasePlanKinds.Plan,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "VT-BULONG",
                    Quantity: 100m,
                    SelectedSupplierName: "Công ty Cơ khí Nam Việt",
                    SelectedUnitPrice: 5000m,
                    SelectedAmount: 500000m),
            ],
            TargetScope: PurchaseTargetScopes.Factory));
        Assert.Equal("KHMH-NM-0001", factoryPlan.Code);
        Assert.Null(factoryPlan.ProjectCode);
        Assert.Equal(PurchaseTargetScopes.Factory, factoryPlan.TargetScope);
        Assert.Equal(WmsWarehouseIds.Factory, factoryPlan.TargetWarehouseId);
        Assert.True(await _db.WmsWarehouses.AnyAsync(w => w.Id == WmsWarehouseIds.Factory));

        var factoryAdhoc = await _plans.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: null,
            Note: "Phát sinh nhà máy",
            Kind: PurchasePlanKinds.Adhoc,
            Lines: [new CreatePurchasePlanLineRequest(MaterialCode: "VT-QUEHAN", Quantity: 20m)],
            TargetScope: PurchaseTargetScopes.Factory));
        Assert.Equal("MHPS-NM-0001", factoryAdhoc.Code);
        Assert.Equal(PurchaseTargetScopes.Factory, factoryAdhoc.TargetScope);

        // Filtering by targetScope
        var factoryList = await _plans.ListAsync(1, 20, null, null, null, null, null, null, targetScope: "factory");
        Assert.Equal(2, factoryList.TotalCount);
        Assert.All(factoryList.Items, i => Assert.Equal(PurchaseTargetScopes.Factory, i.TargetScope));

        var projectList = await _plans.ListAsync(1, 20, null, null, null, null, null, null, targetScope: "project");
        Assert.Single(projectList.Items);
        Assert.Equal("KHMH-0001", projectList.Items[0].Code);

        // Approve factory plan L1 -> L2, then create factory PO
        await _plans.SubmitAsync(factoryPlan.Code);
        await _plans.ApproveL1Async(factoryPlan.Code);
        var approvedPlan = await _plans.ApproveL2Async(factoryPlan.Code);
        Assert.Equal(PurchasePlanStatuses.Approved, approvedPlan!.Status);

        var factoryPlanLineId = approvedPlan.Lines.Single().Id;
        var factoryPo = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: approvedPlan.Code,
            SupplierId: 10,
            OrderDate: new DateOnly(2026, 12, 2),
            Note: "PO nhà máy",
            Lines: [new CreatePurchaseOrderLineRequest(factoryPlanLineId, 100m, 5000m, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));

        Assert.Equal("PO-NM-0001", factoryPo.Code);
        Assert.Null(factoryPo.ProjectCode);
        Assert.Equal(PurchaseTargetScopes.Factory, factoryPo.TargetScope);
        Assert.Equal(WmsWarehouseIds.Factory, factoryPo.TargetWarehouseId);

        // Create project PO to verify separate sequence & targetScope filter
        await _plans.SubmitAsync(projectPlan.Code);
        await _plans.ApproveL1Async(projectPlan.Code);
        var approvedProjPlan = await _plans.ApproveL2Async(projectPlan.Code);
        var projPo = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: approvedProjPlan!.Code,
            SupplierId: 10,
            OrderDate: new DateOnly(2026, 12, 2),
            Note: "PO dự án",
            Lines: [new CreatePurchaseOrderLineRequest(approvedProjPlan.Lines.Single().Id, 50m, 5000m, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));
        Assert.Equal("PO-0001", projPo.Code);
        Assert.Equal(PurchaseTargetScopes.Project, projPo.TargetScope);

        var factoryOrders = await _orders.ListAsync(1, 20, null, null, null, null, null, null, null, null, targetScope: "factory");
        Assert.Single(factoryOrders.Items);
        Assert.Equal("PO-NM-0001", factoryOrders.Items[0].Code);
    }

    [Fact]
    public async Task FactoryPoImportLifecycle_IncreasesFactoryStock_WithoutGeneralOrProject_AndSettlesPo()
    {
        var factoryPo = await CreateAndPlaceFactoryPoAsync("VT-BULONG", qty: 100m, unitPrice: 5200m);

        var preview = await _imports.PreviewImportFromPurchaseOrderAsync(factoryPo.Code);
        Assert.Equal("", preview.ProjectCode);
        Assert.Single(preview.Lines);
        Assert.Equal(100m, preview.Lines[0].Available);

        var draftImport = await _imports.CreateDraftFromPurchaseOrderAsync(factoryPo.Code);
        Assert.Equal(WmsWarehouseIds.Factory, draftImport.WarehouseId);
        Assert.Null(draftImport.Project);
        Assert.Equal("draft", draftImport.Status);

        // CreateImportValidator allows null Project for wh-factory, but rejects null Project without WarehouseId
        var validator = new CreateImportValidator();
        var validFactoryDto = new CreateImportDto(
            "", "02/12/2026", "NCC", factoryPo.Code, 520000m, "draft", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bulong", 100m, "Cái", 5200m)],
            null, "", WmsWarehouseIds.Factory, false, null);
        Assert.True((await validator.ValidateAsync(validFactoryDto)).IsValid);

        var invalidNoProjectNoWarehouse = validFactoryDto with { WarehouseId = "" };
        Assert.False((await validator.ValidateAsync(invalidNoProjectNoWarehouse)).IsValid);

        // Submit -> upload evidence -> Approve
        await _imports.SubmitAsync(draftImport.VoucherCode);
        await _imports.UpdateReceiptEvaluationAsync(draftImport.VoucherCode, "Đủ số lượng, đúng quy cách");
        await _imports.UploadAttachmentAsync(draftImport.VoucherCode, "photo", "hang.jpg", "image/jpeg", new MemoryStream([1, 2, 3]));
        await _imports.UploadAttachmentAsync(draftImport.VoucherCode, "document", "bbgh.pdf", "application/pdf", new MemoryStream([4, 5, 6]));

        var approved = await _imports.ApproveAsync(draftImport.VoucherCode);
        Assert.Equal("approved", approved!.Status);
        Assert.Equal(WmsWarehouseIds.Factory, approved.WarehouseId);

        // wh-factory increased, wh-general & ProjectInventories untouched
        var factoryQty = await _db.WarehouseInventories
            .Where(i => i.WarehouseId == WmsWarehouseIds.Factory && i.MaterialCode == "VT-BULONG")
            .Select(i => i.Qty)
            .SingleAsync();
        Assert.Equal(100m, factoryQty);
        Assert.Empty(await _db.WarehouseInventories.Where(i => i.WarehouseId == WmsWarehouseIds.General).ToListAsync());
        Assert.Empty(await _db.ProjectInventories.ToListAsync());

        // PO & PlanLine settled
        var updatedPo = await _orders.GetByCodeAsync(factoryPo.Code);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Complete, updatedPo!.DeliveryStatus);
        Assert.Equal(100m, updatedPo.Lines.Single().Received);

        var updatedPlan = await _plans.GetByCodeAsync(factoryPo.PlanCode);
        Assert.Equal(100m, updatedPlan!.Lines.Single().ReceivedQty);
    }

    [Fact]
    public async Task StockControllerMatrix_ReturnsSeparatedGeneralAndFactoryColumns_AndMasksPricesForNonPriceViewer()
    {
        await _inventory.EnsureGeneralWarehouseAsync();
        await _inventory.EnsureFactoryWarehouseAsync();

        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-BULONG", Qty = 40m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.Factory, MaterialCode = "VT-BULONG", Qty = 25m });
        await _db.SaveChangesAsync();

        await SeedApprovedFactoryImportAsync("NK-FAC-1", "VT-BULONG", 10m, 2000m, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        await SeedApprovedFactoryImportAsync("NK-FAC-2", "VT-BULONG", 15m, 4000m, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
        // Factory WAC-3 = (10*2000 + 15*4000) / 25 = 80000 / 25 = 3200
        // FactoryValue = 25 * 3200 = 80000

        var adminController = new StockController(_db, _inventory, _adminUser)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, RolePermissionTemplates.AdminRole),
                        new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission),
                    ], "Test")),
                },
            },
        };

        var adminRes = Assert.IsType<OkObjectResult>((await adminController.Matrix(CancellationToken.None)).Result);
        var adminRows = Assert.IsType<List<StockMatrixRowDto>>(adminRes.Value);
        var bulongRow = Assert.Single(adminRows, r => r.MaterialCode == "VT-BULONG");

        Assert.Equal(40m, bulongRow.GeneralActualQty);
        Assert.Equal(25m, bulongRow.FactoryQty);
        Assert.Equal(3200m, bulongRow.FactoryWac3Price);
        Assert.Equal(80000m, bulongRow.FactoryValue);

        // Warehouse keeper without price permission sees qty, masked prices = 0
        var keeperController = new StockController(_db, _inventory, new FakeCurrentUser())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, RolePermissionTemplates.WarehouseRole),
                    ], "Test")),
                },
            },
        };

        var keeperRes = Assert.IsType<OkObjectResult>((await keeperController.Matrix(CancellationToken.None)).Result);
        var keeperRows = Assert.IsType<List<StockMatrixRowDto>>(keeperRes.Value);
        var keeperBulong = Assert.Single(keeperRows, r => r.MaterialCode == "VT-BULONG");

        Assert.Equal(25m, keeperBulong.FactoryQty);
        Assert.Equal(0m, keeperBulong.FactoryWac3Price);
        Assert.Equal(0m, keeperBulong.FactoryValue);
    }

    [Fact]
    public async Task StockControllerMatrix_ReturnsActualExportQtyOnProjectColumns_AndIncludesInactiveMaterialWithExports()
    {
        await _inventory.EnsureGeneralWarehouseAsync();
        await _inventory.EnsureFactoryWarehouseAsync();

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-EXP-01",
            ProjectName = "Dự án Export Test",
            ProjectType = ProjectType.Project,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-INACTIVE-EXP",
            MaterialName = "Vật tư ngừng dùng có xuất",
            Unit = "Cái",
            IsActive = false,
        });
        _db.ProjectInventories.AddRange(
            new ProjectInventory
            {
                ProjectCode = "DA-EXP-01",
                MaterialCode = "VT-BULONG",
                ActualImportQty = 15m,
                ActualExportQty = 10m,
            },
            new ProjectInventory
            {
                ProjectCode = "DA-EXP-01",
                MaterialCode = "VT-INACTIVE-EXP",
                ActualImportQty = 12m,
                ActualExportQty = 12m,
            });
        await _db.SaveChangesAsync();

        var controller = new StockController(_db, _inventory, _adminUser)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, RolePermissionTemplates.AdminRole),
                    ], "Test")),
                },
            },
        };

        var res = Assert.IsType<OkObjectResult>((await controller.Matrix(CancellationToken.None)).Result);
        var rows = Assert.IsType<List<StockMatrixRowDto>>(res.Value);

        var bulongRow = Assert.Single(rows, r => r.MaterialCode == "VT-BULONG");
        var bulongProjectCol = Assert.Single(bulongRow.Projects, p => p.ProjectCode == "DA-EXP-01");
        Assert.Equal(5m, bulongProjectCol.ActualQty);
        Assert.Equal(10m, bulongProjectCol.ActualExportQty);

        var inactiveRow = Assert.Single(rows, r => r.MaterialCode == "VT-INACTIVE-EXP");
        var inactiveProjectCol = Assert.Single(inactiveRow.Projects, p => p.ProjectCode == "DA-EXP-01");
        Assert.Equal(0m, inactiveProjectCol.ActualQty);
        Assert.Equal(12m, inactiveProjectCol.ActualExportQty);
    }

    [Fact]
    public async Task FactoryPurchasingSummary_ComputesPoImportedPaidStockAndNetAllocatedValues()
    {
        await _inventory.EnsureFactoryWarehouseAsync();

        // 1. Approved & Placed factory PO: 100 * 5000 = 500,000
        var factoryPo = await CreateAndPlaceFactoryPoAsync("VT-BULONG", qty: 100m, unitPrice: 5000m);

        // Draft/Cancelled factory PO and Project PO must be excluded from TotalPoAmount
        _db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-NM-DRAFT",
                PlanCode = factoryPo.PlanCode,
                TargetScope = PurchaseTargetScopes.Factory,
                TargetWarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
                OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced,
                TotalAmount = 999999m,
            },
            new PurchaseOrder
            {
                Code = "PO-DA-001",
                PlanCode = factoryPo.PlanCode,
                ProjectCode = "DA-01",
                TargetScope = PurchaseTargetScopes.Project,
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
                TotalAmount = 888888m,
            });

        // 2. Approved factory imports: 60 * 5000 (300,000) + 40 * 6000 (240,000) = 540,000
        //    WAC-3 = 540,000 / 100 = 5400
        await SeedApprovedFactoryImportAsync("NK-SUM-1", "VT-BULONG", 60m, 5000m, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        await SeedApprovedFactoryImportAsync("NK-SUM-2", "VT-BULONG", 40m, 6000m, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));

        // 3. Paid PurchasePayment for factory PO = 220,000 (plus unpaid draft payment excluded)
        _db.PurchasePayments.AddRange(
            new PurchasePayment
            {
                Code = "DNTT-0001",
                PoCode = factoryPo.Code,
                StageNumber = 1,
                Amount = 220000m,
                Status = PurchasePaymentStatuses.Paid,
            },
            new PurchasePayment
            {
                Code = "DNTT-0002",
                PoCode = factoryPo.Code,
                StageNumber = 2,
                Amount = 330000m,
                Status = PurchasePaymentStatuses.Submitted,
            });

        // 4. Current stock in wh-factory: 75 units @ WAC-3 5400 = 405,000
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "VT-BULONG",
            Qty = 75m,
        });

        // 5. Net Factory -> Project allocation:
        //    Outbound: 30 * 5400 = 162,000
        //    Return:    5 * 5400 =  27,000
        //    Net = 135,000
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "XK-NM-0001",
                TransactionType = TransactionType.Export,
                WarehouseId = WmsWarehouseIds.Factory,
                FromWarehouseId = WmsWarehouseIds.Factory,
                BeneficiaryProjectCode = "DA-01",
                IsFactoryDirectIssue = true,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "XK-NM-0001",
                        MaterialCode = "VT-BULONG",
                        Quantity = 30m,
                        UnitPrice = 5400m,
                    },
                ],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "KC-NM-RET-1",
                TransactionType = TransactionType.Transfer,
                FromWarehouseId = "DA-01",
                ToWarehouseId = WmsWarehouseIds.Factory,
                ProjectCode = "DA-01",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "KC-NM-RET-1",
                        MaterialCode = "VT-BULONG",
                        Quantity = 5m,
                        UnitPrice = 5400m,
                    },
                ],
            });

        await _db.SaveChangesAsync();

        var controller = new FactoryPurchasingController(_dashboard);
        var ok = Assert.IsType<OkObjectResult>((await controller.Summary(CancellationToken.None)).Result);
        var summary = Assert.IsType<FactoryPurchasingSummaryDto>(ok.Value);

        Assert.Equal(500000m, summary.TotalPoAmount);
        Assert.Equal(540000m, summary.TotalImportedValue);
        Assert.Equal(220000m, summary.TotalPaidAmount);
        Assert.Equal(75m, summary.CurrentStockQty);
        Assert.Equal(405000m, summary.CurrentStockValue);
        Assert.Equal(135000m, summary.TotalAllocatedToProjectsValue);
    }

    [Fact]
    public async Task FactoryPurchasePlan_ReviseAndRemake_PreservesFactoryScopeAndNmPrefix()
    {
        var factoryPlan = await _plans.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: null,
            Note: "Factory plan to reject",
            Kind: PurchasePlanKinds.Plan,
            Lines: [new CreatePurchasePlanLineRequest(MaterialCode: "VT-BULONG", Quantity: 10m)],
            TargetScope: PurchaseTargetScopes.Factory));
        await _plans.SubmitAsync(factoryPlan.Code);
        await _plans.RejectAsync(factoryPlan.Code, new RejectPurchasePlanRequest("Sai số lượng"));

        var remade = await _plans.RemakeAsync(factoryPlan.Code);
        Assert.Equal("KHMH-NM-0002", remade.Code);
        Assert.Equal(PurchaseTargetScopes.Factory, remade.TargetScope);
        Assert.Equal(WmsWarehouseIds.Factory, remade.TargetWarehouseId);
        Assert.Null(remade.ProjectCode);

        await _plans.SubmitAsync(remade.Code);
        await _plans.ApproveL1Async(remade.Code);
        await _plans.ApproveL2Async(remade.Code);

        var revised = await _plans.ReviseAsync(remade.Code);
        Assert.Equal("KHMH-NM-0003", revised.Code);
        Assert.Equal(PurchaseTargetScopes.Factory, revised.TargetScope);
        Assert.Equal(WmsWarehouseIds.Factory, revised.TargetWarehouseId);
        Assert.Null(revised.ProjectCode);
    }

    [Fact]
    public void PurchasePlanLine_RemainingOrderableQty_SubtractsOrderedAndFactoryIssued()
    {
        var line = new PurchasePlanLine
        {
            Quantity = 100m,
            OrderedQty = 40m,
            FactoryIssuedQty = 25m,
        };
        Assert.Equal(35m, line.RemainingOrderableQty);

        line.FactoryIssuedQty = 80m;
        Assert.Equal(0m, line.RemainingOrderableQty);
    }

    private async Task SeedApprovedFactoryImportAsync(
        string ticketCode, string materialCode, decimal qty, decimal unitPrice, DateTime approvedAt)
    {
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = ticketCode,
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            IsDirectProcurement = false,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = approvedAt,
            CreatedAt = approvedAt,
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = ticketCode,
                    MaterialCode = materialCode,
                    Quantity = qty,
                    UnitPrice = unitPrice,
                },
            ],
        });
        await _db.SaveChangesAsync();
    }

    private async Task<PurchaseOrderDetailDto> CreateAndPlaceFactoryPoAsync(
        string materialCode, decimal qty, decimal unitPrice)
    {
        var plan = await _plans.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: null,
            Note: "KHMH nhà máy",
            Kind: PurchasePlanKinds.Plan,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: materialCode,
                    Quantity: qty,
                    SelectedSupplierName: "Công ty Cơ khí Nam Việt",
                    SelectedUnitPrice: unitPrice,
                    SelectedAmount: qty * unitPrice),
            ],
            TargetScope: PurchaseTargetScopes.Factory));

        await _plans.SubmitAsync(plan.Code);
        await _plans.ApproveL1Async(plan.Code);
        var approvedPlan = await _plans.ApproveL2Async(plan.Code);

        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: approvedPlan!.Code,
            SupplierId: 10,
            OrderDate: new DateOnly(2026, 12, 2),
            Note: "PO nhà máy",
            Lines: [new CreatePurchaseOrderLineRequest(approvedPlan.Lines.Single().Id, qty, unitPrice, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));

        await _orders.ApproveAsync(po.Code);
        return (await _orders.PlaceAsync(po.Code))!;
    }

    private sealed class AdminCurrentUser : ICurrentUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Email => "admin@namviet.vn";
        public string Name => "Admin Test";
        public string EmployeeCode => "NV-ADMIN";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles => [RolePermissionTemplates.AdminRole];
        public IReadOnlyList<string> Permissions => [PriceVisibility.Permission];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) => true;
    }
}
