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
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class Wave2PoVatAndPaymentTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new()
    {
        Roles = [RolePermissionTemplates.AdminRole],
        Permissions = [.. PermissionCatalog.All],
    };
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;
    private readonly PurchaseOrderReceiptService _receipts;
    private readonly ImportApplicationService _imports;
    private readonly PurchasePaymentService _payments;
    private readonly InventoryDomainService _inventory;

    public Wave2PoVatAndPaymentTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"wave2-povat-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _inventory = new InventoryDomainService(_db);
        var activity = new FakeActivityEventWriter();
        var storage = new FakeFileStorage();

        _plans = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _user,
            activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            _inventory);

        _orders = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            _plans,
            _user,
            activity,
            storage,
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator(),
            _inventory);

        _receipts = new PurchaseOrderReceiptService(_db, new FakePurchaseWarrantyService());

        _imports = new ImportApplicationService(
            _db,
            _inventory,
            new ProjectBudgetService(_db, _inventory),
            new StocktakeFreezeGuard(_db),
            _user,
            _receipts,
            new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(),
            storage,
            activity);

        _payments = new PurchasePaymentService(
            _db,
            new PurchasePaymentCodeGenerator(_db),
            _user,
            activity,
            new CreatePurchasePaymentRequestValidator());

        SeedBaseline();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Dispose();
    }

    private void SeedBaseline()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-VAT2",
            ProjectName = "Dự án VAT Wave 2",
            PmName = "PM",
            StartDate = new DateOnly(2026, 1, 1),
            Status = ProjectStatus.Active,
            MaterialBudget = 50_000_000m,
        });
        _db.MaterialCategories.Add(new MaterialCategory { Id = 1, Code = "CAT-1", Name = "Vật tư", Level = 1 });
        _db.Materials.AddRange(
            new Material { MaterialCode = "VT-THEP-8", MaterialName = "Thép 8%", CategoryId = 1, Unit = "Cây", IsActive = true },
            new Material { MaterialCode = "VT-VAN-10", MaterialName = "Van 10%", CategoryId = 1, Unit = "Cái", IsActive = true });
        _db.Suppliers.Add(new Supplier
        {
            Id = 5,
            SupplierCode = "NCC-VAT",
            SupplierName = "NCC VAT Alpha",
            ApprovalStatus = SupplierApprovalStatuses.Approved,
            MaxDebtDays = 30,
        });
        _db.SaveChanges();
    }

    private async Task<PurchasePlanDetailDto> SeedApprovedPlanAsync()
    {
        var created = await _plans.CreateAsync(new CreatePurchasePlanRequest("DA-VAT2", "KHMH VAT"));
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-THEP-8",
            ProductName = "Thép 8%",
            Unit = "Cây",
            Quantity = 10m,
            KgPerUnit = 20m,
            SelectedSupplierName = "NCC VAT Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 10_000m,
            BudgetAmount = 2_000_000m,
        });
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 2,
            MaterialCode = "VT-VAN-10",
            ProductName = "Van 10%",
            Unit = "Cái",
            Quantity = 5m,
            SelectedSupplierName = "NCC VAT Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 100_000m,
            BudgetAmount = 500_000m,
        });
        _plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await _plans.SubmitAsync(plan.Code);
        await _plans.ApproveL1Async(plan.Code);
        return (await _plans.ApproveL2Async(plan.Code))!;
    }

    [Fact]
    public void EfModel_HasWave2InvoiceAndVatSchemaProperties()
    {
        var tx = _db.Model.FindEntityType(typeof(WarehouseTransaction))!;
        Assert.NotNull(tx.FindProperty(nameof(WarehouseTransaction.InvoiceDate)));
        Assert.Equal(200, tx.FindProperty(nameof(WarehouseTransaction.DnttNumber))!.GetMaxLength());

        var txItem = _db.Model.FindEntityType(typeof(WarehouseTransactionItem))!;
        Assert.NotNull(txItem.FindProperty(nameof(WarehouseTransactionItem.VatPercent)));

        var poItem = _db.Model.FindEntityType(typeof(PurchaseOrderItem))!;
        Assert.NotNull(poItem.FindProperty(nameof(PurchaseOrderItem.VatPercent)));
    }

    [Fact]
    public async Task A5_PoVat_FlowsThroughPoRevision_ImportWithPriceMasking_AndDnttAutoInheritance()
    {
        var plan = await SeedApprovedPlanAsync();
        var line1 = plan.Lines[0]; // 10 * 20kg * 10,000 = 2,000,000
        var line2 = plan.Lines[1]; // 5 * 100,000 = 500,000

        // Reject invalid VatPercent (< 0 or > 100)
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 5, null, null,
            [new CreatePurchaseOrderLineRequest(line1.Id, 10m, 10_000m, null, null, VatPercent: -1m)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])])));
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 5, null, null,
            [new CreatePurchaseOrderLineRequest(line1.Id, 10m, 10_000m, null, null, VatPercent: 101m)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])])));

        // Create PO with mixed VAT (8% and 10%): TotalAmount remains pre-VAT = 2,500,000
        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 5, null, "PO có VAT",
            [
                new CreatePurchaseOrderLineRequest(line1.Id, 10m, 10_000m, null, null, KgPerUnit: 20m, VatPercent: 8m),
                new CreatePurchaseOrderLineRequest(line2.Id, 5m, 100_000m, null, null, VatPercent: 10m),
            ],
            Installments:
            [
                new PurchaseOrderInstallmentRequest(1, 50m, ["INVOICE"]),
                new PurchaseOrderInstallmentRequest(2, 50m, ["INVOICE"]),
            ]));

        Assert.Equal(2_500_000m, po.TotalAmount);
        Assert.Equal(210_000m, po.VatAmount); // 2,000,000*8% (160k) + 500,000*10% (50k)
        Assert.Equal(2_710_000m, po.TotalAfterVat);
        Assert.Equal(8m, po.Lines[0].VatPercent);
        Assert.Equal(160_000m, po.Lines[0].VatAmount);
        Assert.Equal(2_160_000m, po.Lines[0].TotalAfterVat);

        await _orders.ApproveAsync(po.Code);
        await _orders.PlaceAsync(po.Code);

        // PO Revision changing line2 VAT from 10% -> 12%
        var rev = await _orders.CreateRevisionAsync(po.Code, new CreatePurchaseOrderRevisionRequest("Đổi VAT dòng 2"));
        var revUpdated = await _orders.UpdateRevisionAsync(po.Code, rev!.Id, new UpdatePurchaseOrderRevisionRequest(
            "Đổi VAT dòng 2 lên 12%",
            po.OrderDate,
            po.Note,
            [
                new UpdatePurchaseOrderRevisionLineRequest(po.Lines[0].Id, line1.Id, 10m, 10_000m, null, null, KgPerUnit: 20m, VatPercent: 8m),
                new UpdatePurchaseOrderRevisionLineRequest(po.Lines[1].Id, line2.Id, 5m, 100_000m, null, null, VatPercent: 12m),
            ]));
        Assert.Equal(PurchaseOrderRevisionChangeTypes.Unchanged, revUpdated!.Lines[0].ChangeType);
        Assert.Equal(PurchaseOrderRevisionChangeTypes.Modified, revUpdated.Lines[1].ChangeType);
        Assert.Equal(10m, revUpdated.Lines[1].PrevVatPercent);
        Assert.Equal(12m, revUpdated.Lines[1].VatPercent);
        Assert.Equal(220_000m, revUpdated.VatAmount); // 160k + 60k
        Assert.Equal(2_720_000m, revUpdated.TotalAfterVat);

        await _orders.SubmitRevisionAsync(po.Code, rev.Id);
        await _orders.ApproveRevisionL1Async(po.Code, rev.Id);
        await _orders.ApproveRevisionL2Async(po.Code, rev.Id);

        var reloadedPo = await _orders.GetByCodeAsync(po.Code);
        Assert.Equal(2_500_000m, reloadedPo!.TotalAmount); // still pre-VAT!
        Assert.Equal(220_000m, reloadedPo.VatAmount);
        Assert.Equal(12m, reloadedPo.Lines[1].VatPercent);

        // PO -> Import preview & draft carry VatPercent; ImportsController masks when !CanViewPrices
        var preview = await _imports.PreviewImportFromPurchaseOrderAsync(po.Code);
        Assert.Equal(8m, preview.Lines[0].VatPercent);
        Assert.Equal(12m, preview.Lines[1].VatPercent);

        var imp = await _imports.CreateDraftFromPurchaseOrderAsync(po.Code);
        Assert.Equal(2_500_000m, imp.TotalValue);
        Assert.Equal(220_000m, imp.VatAmount);
        Assert.Equal(2_720_000m, imp.TotalAfterVat);
        Assert.Equal(8m, imp.Items[0].VatPercent);
        Assert.Equal(12m, imp.Items[1].VatPercent);

        // Warehouse keeper (!CanViewPrices) sees 0 for VatPercent, VatAmount, TotalAfterVat and UpdateAsync preserves DB VatPercent
        var keeperId = Guid.NewGuid();
        var keeperUser = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.imports.view:all", "wms.imports.create", "wms.imports.update"],
        };
        _db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-VAT2",
            UserId = keeperId,
            DisplayName = "Thủ kho",
        });
        await _db.SaveChangesAsync();
        var keeperCtrl = new ImportsController(
            _imports,
            new ImportExcelService(_db),
            new WmsVoucherExcelExportService(),
            new CreateImportValidator(),
            new FakeFileStorage(),
            new ProjectWarehouseAccessService(_db, keeperUser),
            _db,
            keeperUser)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, RolePermissionTemplates.WarehouseRole),
                        new Claim(PermissionCatalog.ClaimType, "wms.imports.view:all"),
                        new Claim(PermissionCatalog.ClaimType, "wms.imports.create"),
                        new Claim(PermissionCatalog.ClaimType, "wms.imports.update"),
                    ], "Test")),
                },
            },
        };

        var keeperPreview = Assert.IsType<PoImportPreviewDto>(
            Assert.IsType<OkObjectResult>((await keeperCtrl.PreviewFromPurchaseOrder(po.Code, null, CancellationToken.None)).Result).Value);
        Assert.All(keeperPreview.Lines, l =>
        {
            Assert.Equal(0m, l.UnitPrice);
            Assert.Equal(0m, l.VatPercent);
        });

        var keeperGet = Assert.IsType<ImportDto>(
            Assert.IsType<OkObjectResult>((await keeperCtrl.GetById(imp.Id, CancellationToken.None)).Result).Value);
        Assert.Equal(0m, keeperGet.VatAmount);
        Assert.Equal(0m, keeperGet.TotalAfterVat);
        Assert.All(keeperGet.Items, i =>
        {
            Assert.Equal(0m, i.UnitPrice);
            Assert.Equal(0m, i.VatPercent);
            Assert.Equal(0m, i.VatAmount);
            Assert.Equal(0m, i.TotalAfterVat);
        });

        // Keeper updates note sending 0 prices -> DB VatPercent (8% and 12%) must be preserved!
        var keeperUpdateService = new ImportApplicationService(
            _db, _inventory, new ProjectBudgetService(_db, _inventory), new StocktakeFreezeGuard(_db),
            keeperUser, _receipts, new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(), new FakeFileStorage(), new FakeActivityEventWriter());
        await keeperUpdateService.UpdateAsync(imp.Id, new CreateImportDto(
            imp.VoucherCode, imp.Date, imp.Supplier, imp.ReferenceCode, 0m, "draft", "pending", "", "",
            keeperGet.Items, null, "Keeper updated note", imp.WarehouseId, false, imp.Project, imp.PlanCode));
        var adminAfterKeeperUpdate = await _imports.GetByIdAsync(imp.Id);
        Assert.Equal(220_000m, adminAfterKeeperUpdate!.VatAmount);
        Assert.Equal(8m, adminAfterKeeperUpdate.Items[0].VatPercent);
        Assert.Equal(12m, adminAfterKeeperUpdate.Items[1].VatPercent);

        // PO -> ĐNTT NextStage & CreateFromPo auto-inherit mixed/uniform VAT (even > 10%!)
        var nextStage = await _payments.GetNextStageAsync(po.Code);
        Assert.NotNull(nextStage);
        Assert.Equal(1_250_000m, nextStage!.PreVatAmount);
        Assert.Null(nextStage.VatPercent); // mixed 8% & 12%
        Assert.Equal(110_000m, nextStage.VatAmount); // 50% of (160k + 60k)
        Assert.NotNull(nextStage.DefaultVatLines);
        Assert.Equal(2, nextStage.DefaultVatLines!.Count);
        Assert.Equal(8m, nextStage.DefaultVatLines[0].VatRate);
        Assert.Equal(12m, nextStage.DefaultVatLines[1].VatRate);

        await _orders.UploadInstallmentDocumentAsync(
            po.Code, 1, "INVOICE", "inv1.pdf", "application/pdf", new MemoryStream([1, 2, 3]));

        // Auto-generate VatLines when request omits VatLines/VatPercent/VatAmount
        var payment1 = await _payments.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            po.Code, "HD-VAT-1", null, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)), "Auto inherit"));
        Assert.Equal(1_250_000m, payment1.PreVatAmount);
        Assert.Null(payment1.VatPercent);
        Assert.Equal(110_000m, payment1.VatAmount);
        Assert.Equal(1_360_000m, payment1.Amount);
        Assert.NotNull(payment1.VatLines);
        Assert.Equal(80_000m, payment1.VatLines![0].VatAmount);
        Assert.Equal(30_000m, payment1.VatLines[1].VatAmount);

        await _payments.SubmitAsync(payment1.Code);
        await _payments.MarkPaidAsync(payment1.Code);
        await _orders.CompleteInstallmentAsync(po.Code, 1);
        await _orders.UploadInstallmentDocumentAsync(
            po.Code, 2, "INVOICE", "inv2.pdf", "application/pdf", new MemoryStream([1, 2, 3]));

        // Partial VatLines defaults missing line rate to item.VatPercent (12%) cleanly even though >10%
        var payment2 = await _payments.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            po.Code,
            "HD-VAT-2",
            null,
            DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)),
            "Partial override",
            VatLines: [new CreatePurchasePaymentVatLineRequest(po.Lines[0].Id, VatRate: 8m)]));
        Assert.Equal(110_000m, payment2.VatAmount);
        Assert.Equal(12m, payment2.VatLines!.Single(l => l.PoItemId == po.Lines[1].Id).VatRate);
    }

    [Fact]
    public async Task A5_NextStage_UniformPositiveVat_ExposesUniformVatPercent()
    {
        var plan = await SeedApprovedPlanAsync();
        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 5, null, null,
            [
                new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 10m, 10_000m, null, null, KgPerUnit: 20m, VatPercent: 8m),
                new CreatePurchaseOrderLineRequest(plan.Lines[1].Id, 5m, 100_000m, null, null, VatPercent: 8m),
            ],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));
        await _orders.ApproveAsync(po.Code);

        var next = await _payments.GetNextStageAsync(po.Code);
        Assert.NotNull(next);
        Assert.Equal(8m, next!.VatPercent);
        Assert.Equal(200_000m, next.VatAmount); // 2,500,000 * 8%
    }
}
