using System.Reflection;
using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Warehouse;

public sealed class WmsPurchasingUpgradeTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly IdentityDbContext _identityDb;
    private readonly InventoryDomainService _inventory;
    private readonly StocktakeFreezeGuard _freezeGuard;
    private readonly FakeCurrentUser _user = new()
    {
        Roles = [RolePermissionTemplates.AdminRole],
        Permissions = [.. PermissionCatalog.All],
    };
    private readonly ImportApplicationService _imports;
    private readonly ExportApplicationService _exports;
    private readonly TransferApplicationService _transfers;
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;
    private readonly PurchasingDashboardService _dashboard;
    private readonly WmsReportService _reports;
    private readonly WmsVoucherExcelExportService _excel = new();

    public WmsPurchasingUpgradeTests()
    {
        var whOptions = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"wms-upgrade-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(whOptions);

        var idOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"wms-upgrade-id-{Guid.NewGuid():N}")
            .Options;
        _identityDb = new IdentityDbContext(idOptions);

        _inventory = new InventoryDomainService(_db);
        _freezeGuard = new StocktakeFreezeGuard(_db);
        var activity = new FakeActivityEventWriter();
        var storage = new FakeFileStorage();
        var budget = new FakeProjectBudgetService();

        _imports = new ImportApplicationService(
            _db,
            _inventory,
            budget,
            _freezeGuard,
            _user,
            new PurchaseOrderReceiptService(_db, new FakePurchaseWarrantyService()),
            new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(),
            storage,
            activity);

        _exports = new ExportApplicationService(
            _db,
            _inventory,
            _freezeGuard,
            _user,
            new FakeWmsCatalogQueryService(),
            _imports);

        _transfers = new TransferApplicationService(_db, _inventory, _freezeGuard, _user);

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

        _dashboard = new PurchasingDashboardService(_db, _identityDb, _inventory);
        _reports = new WmsReportService(_db);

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
        _db.WmsSettings.AddRange(
            new WmsSetting { Key = WmsSettingsKeys.GeneralWarehouseId, Value = WmsWarehouseIds.General },
            new WmsSetting { Key = WmsSettingsKeys.FactoryWarehouseId, Value = WmsWarehouseIds.Factory });

        _db.WmsWarehouses.AddRange(
            new WmsWarehouse
            {
                Id = WmsWarehouseIds.General,
                Code = "KHO-TONG",
                Name = "Kho tồn",
                Group = "Kho tồn",
                Status = "active",
            },
            new WmsWarehouse
            {
                Id = WmsWarehouseIds.Factory,
                Code = "KHO-NHA-MAY",
                Name = "Kho vật tư phụ",
                Group = "Kho vật tư phụ",
                Status = "active",
            });

        _db.Projects.AddRange(
            new Project
            {
                ProjectCode = "DA-01",
                ProjectName = "Dự án Hạ Tầng 01",
                PmName = "Nguyễn Văn A",
                StartDate = new DateOnly(2026, 1, 1),
                Status = ProjectStatus.Active,
            },
            new Project
            {
                ProjectCode = "DA-02",
                ProjectName = "Dự án Nhà Xưởng 02",
                PmName = "Trần Thị B",
                StartDate = new DateOnly(2026, 1, 1),
                Status = ProjectStatus.Active,
            });

        _db.MaterialCategories.Add(new MaterialCategory
        {
            Id = 1,
            Code = "CAT-01",
            Name = "Vật tư cơ khí",
            Level = 1,
            IsActive = true,
        });

        _db.Materials.AddRange(
            new Material
            {
                MaterialCode = "VT-BULONG",
                MaterialName = "Bu lông M12",
                CategoryId = 1,
                Unit = "Cái",
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "VT-THEP",
                MaterialName = "Thép hình H200",
                CategoryId = 1,
                Unit = "Cây",
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "VT-ZERO",
                MaterialName = "Vật tư tồn đầu kỳ 0đ",
                CategoryId = 1,
                Unit = "Bộ",
                IsActive = true,
            });

        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-01",
            SupplierName = "Công ty Cơ khí Nam Việt",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });

        _db.SaveChanges();
    }

    private static ClaimsPrincipal BuildPrincipal(bool canViewPrices, params string[] permissions)
    {
        var claims = permissions.Select(p => new Claim(PermissionCatalog.ClaimType, p)).ToList();
        if (canViewPrices && !permissions.Contains(PriceVisibility.Permission, StringComparer.Ordinal))
            claims.Add(new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private async Task<PurchasePlanDetailDto> SeedApprovedPlanAsync(
        string projectCode, string kind, string materialCode, decimal qty)
    {
        var created = await _plans.CreateAsync(new CreatePurchasePlanRequest(projectCode, "Ghi chú", Kind: kind));
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);
        var mat = await _db.Materials.FirstAsync(m => m.MaterialCode == materialCode);

        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = materialCode,
            ProductName = mat.MaterialName,
            Unit = mat.Unit,
            Quantity = qty,
            ProposalSupplierName = "Công ty Cơ khí Nam Việt",
            SelectedSupplierName = "Công ty Cơ khí Nam Việt",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 10_000m,
            BudgetAmount = 10_000m * qty,
        });
        _plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();

        await _plans.SubmitAsync(plan.Code);
        await _plans.ApproveL1Async(plan.Code);
        return (await _plans.ApproveL2Async(plan.Code))!;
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

    private async Task SeedImportEvidenceAsync(string importId)
    {
        await _imports.UpdateReceiptEvaluationAsync(importId, "Đạt kiểm tra chất lượng");
        await using var photo = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]);
        await _imports.UploadAttachmentAsync(importId, "photo", "bien-ban.jpg", "image/jpeg", photo);
        await using var doc = new MemoryStream([0x25, 0x50, 0x44, 0x46]);
        await _imports.UploadAttachmentAsync(importId, "document", "hoa-don.pdf", "application/pdf", doc);
    }

    // ---------- [1] Constants & EF Core Schema Checks ----------

    [Fact]
    public void EfModel_HasNewUpgradeColumns_AndFactoryExportPurposesNormalizesBothCodesAndLabels()
    {
        var txEntity = _db.Model.FindEntityType(typeof(WarehouseTransaction))!;
        Assert.NotNull(txEntity.FindProperty(nameof(WarehouseTransaction.ExportPurpose)));
        Assert.NotNull(txEntity.FindProperty(nameof(WarehouseTransaction.IsInvoiced)));
        Assert.NotNull(txEntity.FindProperty(nameof(WarehouseTransaction.InvoicedById)));
        Assert.NotNull(txEntity.FindProperty(nameof(WarehouseTransaction.InvoicedByName)));
        Assert.NotNull(txEntity.FindProperty(nameof(WarehouseTransaction.InvoicedAt)));

        var planLineEntity = _db.Model.FindEntityType(typeof(PurchasePlanLine))!;
        Assert.NotNull(planLineEntity.FindProperty(nameof(PurchasePlanLine.GeneralIssuedQty)));

        Assert.Equal("che_tao", FactoryExportPurposes.Normalize("che_tao"));
        Assert.Equal("che_tao", FactoryExportPurposes.Normalize("CHẾ TẠO"));
        Assert.Equal("lap_dat", FactoryExportPurposes.Normalize("lap_dat"));
        Assert.Equal("lap_dat", FactoryExportPurposes.Normalize("LẮP ĐẶT"));
        Assert.Null(FactoryExportPurposes.Normalize("invalid_purpose"));

        Assert.Equal("CHẾ TẠO", FactoryExportPurposes.DisplayLabel("che_tao"));
        Assert.Equal("LẮP ĐẶT", FactoryExportPurposes.DisplayLabel("lap_dat"));
    }

    // ---------- [2] Kho vat tu phu: Required ExportPurpose, No IsFactoryDirectIssue, Project Exports Endpoint ----------

    [Fact]
    public async Task FactoryTransfer_RequiresExportPurpose_RejectsDirectIssue_AndEnforcesOnApprove()
    {
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "VT-BULONG",
            Qty = 100m,
        });
        await SeedApprovedFactoryImportAsync("NK-FAC-1", "VT-BULONG", 100m, 5000m, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        // 1. Missing ExportPurpose on Create -> DomainRuleException
        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "pending", "Admin", "", null, "DA-01",
            IsFactoryDirectIssue: false, ExportPurpose: null)));

        // 2. General -> Project MUST reject IsFactoryDirectIssue = true (Kho tồn goes via Kho dự án)
        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.General, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "pending", "Admin", "", null, "DA-01",
            IsFactoryDirectIssue: true, ExportPurpose: null)));

        // 3. Create valid pending Factory -> Project with "LẮP ĐẶT" label (Cách B: IsFactoryDirectIssue = true)
        var created = await _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "pending", "Admin", "", null, "DA-01",
            IsFactoryDirectIssue: true, ExportPurpose: "LẮP ĐẶT"));
        Assert.True(created.IsFactoryDirectIssue);
        Assert.Equal("lap_dat", created.ExportPurpose);
        Assert.Equal("LẮP ĐẶT", created.ExportPurposeLabel);

        // 4. Reject invalid ExportPurpose on Update; IsFactoryDirectIssue stays true for Factory -> Project
        var updated = await _transfers.UpdateAsync(created.Id, new CreateTransferDto(
            created.VoucherCode, "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "pending", "Admin", "", null, "DA-01",
            IsFactoryDirectIssue: false, ExportPurpose: FactoryExportPurposes.Manufacture));
        Assert.NotNull(updated);
        Assert.True(updated!.IsFactoryDirectIssue);
        Assert.Equal("che_tao", updated.ExportPurpose);

        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.UpdateAsync(created.Id, new CreateTransferDto(
            created.VoucherCode, "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "pending", "Admin", "", null, "DA-01",
            IsFactoryDirectIssue: true, ExportPurpose: "other")));

        // 5. Legacy DB pending factory transfer with NULL ExportPurpose must fail ApproveAsync cleanly
        var legacyPending = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "KC-LEG-NULL",
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.Factory,
            BeneficiaryProjectCode = "DA-01",
            ApprovalStatus = ApprovalStatus.Pending,
            ExportPurpose = null,
            Items = [new WarehouseTransactionItem { TicketCode = "KC-LEG-NULL", MaterialCode = "VT-BULONG", Quantity = 5m }],
        };
        _db.WarehouseTransactions.Add(legacyPending);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.ApproveAsync(legacyPending.Id.ToString()));
    }

    [Fact]
    public async Task FactoryProjectExports_AggregatesFiltersMasksPrices_AndBuildsStyledWorkbook()
    {
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "VT-BULONG",
            Qty = 100m,
        });
        await SeedApprovedFactoryImportAsync("NK-FAC-PR", "VT-BULONG", 100m, 5000m, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        await _transfers.CreateAsync(new CreateTransferDto(
            "", "05/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 12m, "Cái")],
            "approved", "Admin", "", null, "DA-01", ExportPurpose: FactoryExportPurposes.Manufacture));
        await _transfers.CreateAsync(new CreateTransferDto(
            "", "06/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 8m, "Cái")],
            "approved", "Admin", "", null, "DA-01", ExportPurpose: FactoryExportPurposes.Manufacture));
        await _transfers.CreateAsync(new CreateTransferDto(
            "", "07/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "approved", "Admin", "", null, "DA-02", ExportPurpose: FactoryExportPurposes.Installation));

        var adminCtrl = new FactoryPurchasingController(_dashboard)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: true) },
            },
        };

        var allRes = Assert.IsType<OkObjectResult>((await adminCtrl.ProjectExports(ct: CancellationToken.None)).Result);
        var allReport = Assert.IsType<FactoryProjectExportsReportDto>(allRes.Value);
        Assert.Equal(30m, allReport.GrandTotalQty);
        Assert.Equal(150_000m, allReport.GrandTotalValue);
        Assert.Equal(2, allReport.Projects.Count);

        var da01Summary = Assert.Single(allReport.Projects, p => p.ProjectCode == "DA-01");
        Assert.Equal(20m, da01Summary.TotalQty);
        Assert.Equal(20m, da01Summary.ManufactureQty);
        Assert.Equal(0m, da01Summary.InstallationQty);
        Assert.Equal(2, da01Summary.VoucherCount);

        // Filter by exportPurpose = lap_dat
        var filteredRes = Assert.IsType<OkObjectResult>((await adminCtrl.ProjectExports(
            exportPurpose: "LẮP ĐẶT", ct: CancellationToken.None)).Result);
        var filteredReport = Assert.IsType<FactoryProjectExportsReportDto>(filteredRes.Value);
        var row = Assert.Single(filteredReport.Rows);
        Assert.Equal("DA-02", row.ProjectCode);
        Assert.Equal("lap_dat", row.ExportPurpose);
        Assert.Equal("LẮP ĐẶT", row.ExportPurposeLabel);
        Assert.Equal(10m, row.TotalQty);
        Assert.Equal(50_000m, row.TotalValue);

        // Non-price viewer sees quantities & counts, zero monetary fields
        var keeperCtrl = new FactoryPurchasingController(_dashboard)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: false) },
            },
        };
        var maskedRes = Assert.IsType<OkObjectResult>((await keeperCtrl.ProjectExports(ct: CancellationToken.None)).Result);
        var maskedReport = Assert.IsType<FactoryProjectExportsReportDto>(maskedRes.Value);
        Assert.Equal(30m, maskedReport.GrandTotalQty);
        Assert.Equal(0m, maskedReport.GrandTotalValue);
        Assert.All(maskedReport.Rows, r =>
        {
            Assert.Equal(0m, r.UnitPrice);
            Assert.Equal(0m, r.TotalValue);
        });

        // Export Excel omits price columns when masked
        var fileRes = Assert.IsType<FileContentResult>(await keeperCtrl.ExportProjectExports(ct: CancellationToken.None));
        using var ms = new MemoryStream(fileRes.FileContents);
        using var wb = new XLWorkbook(ms);
        Assert.Equal(2, wb.Worksheets.Count);
        var detailHeaders = Enumerable.Range(1, 10)
            .Select(c => wb.Worksheet(1).Cell(1, c).GetString())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
        Assert.DoesNotContain("Đơn giá", detailHeaders);
        Assert.DoesNotContain("Thành tiền", detailHeaders);
    }

    // ---------- [3] Kho ton -> Kho du an + GeneralIssuedQty + PO/PlanRevision Guards ----------

    [Fact]
    public async Task GeneralToProjectTransfer_Uses12mWacThenLatestImportThenZero_UpdatesPlanLineAndReversesOnUnapprove()
    {
        var now = DateTime.UtcNow;
        await _inventory.EnsureGeneralWarehouseAsync();
        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-BULONG", Qty = 100m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-THEP", Qty = 50m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-ZERO", Qty = 20m });

        // VT-BULONG has two approved imports within 12 months: (40*1000 + 60*2000)/100 = 1600
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-GEN-12M-1",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = now.AddDays(-60),
                CreatedAt = now.AddDays(-60),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-12M-1", MaterialCode = "VT-BULONG", Quantity = 40m, UnitPrice = 1000m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-GEN-12M-2",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = now.AddDays(-10),
                CreatedAt = now.AddDays(-10),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-12M-2", MaterialCode = "VT-BULONG", Quantity = 60m, UnitPrice = 2000m }],
            },
            // VT-THEP only has historical imports older than 12 months -> fallback picks LATEST approved import (9000)
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-GEN-OLD-1",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = now.AddYears(-2).AddDays(-5),
                CreatedAt = now.AddYears(-2).AddDays(-5),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-OLD-1", MaterialCode = "VT-THEP", Quantity = 20m, UnitPrice = 7000m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-GEN-OLD-2",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = now.AddYears(-2),
                CreatedAt = now.AddYears(-2),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-OLD-2", MaterialCode = "VT-THEP", Quantity = 30m, UnitPrice = 9000m }],
            });
        await _db.SaveChangesAsync();

        var plan = await SeedApprovedPlanAsync("DA-01", PurchasePlanKinds.Adhoc, "VT-BULONG", qty: 30m);
        var planLineId = plan.Lines.Single().Id;

        var pending = await _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.General, "",
            [
                new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 12m, "Cái", PurchasePlanLineId: planLineId),
                new TransferItemDto("VT-THEP", "VT-THEP", "Thép hình H200", 5m, "Cây"),
                new TransferItemDto("VT-ZERO", "VT-ZERO", "Vật tư tồn đầu kỳ 0đ", 4m, "Bộ"),
            ],
            "pending", "Admin", "Cấp từ Kho tồn", null, "DA-01",
            IsFactoryDirectIssue: false, ExportPurpose: "CHẾ TẠO")); // ignored cleanly for non-factory

        Assert.Null(pending.ExportPurpose);

        var approved = await _transfers.ApproveAsync(pending.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved!.Status);
        Assert.Equal(2000m, approved.Items.Single(i => i.Sku == "VT-BULONG").UnitPrice);
        Assert.Equal(9000m, approved.Items.Single(i => i.Sku == "VT-THEP").UnitPrice);
        Assert.Equal(0m, approved.Items.Single(i => i.Sku == "VT-ZERO").UnitPrice);

        var genBulong = await _db.WarehouseInventories.AsNoTracking()
            .SingleAsync(w => w.WarehouseId == WmsWarehouseIds.General && w.MaterialCode == "VT-BULONG");
        Assert.Equal(88m, genBulong.Qty);

        var projBulong = await _db.ProjectInventories.AsNoTracking()
            .SingleAsync(p => p.ProjectCode == "DA-01" && p.MaterialCode == "VT-BULONG");
        Assert.Equal(12m, projBulong.ActualInventoryQty);

        var lineAfterApprove = await _db.PurchasePlanLines.AsNoTracking().SingleAsync(l => l.Id == planLineId);
        Assert.Equal(12m, lineAfterApprove.GeneralIssuedQty);
        Assert.Equal(18m, lineAfterApprove.RemainingOrderableQty);

        // PO cannot order more than RemainingOrderableQty (30 - 12 = 18)
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new CreatePurchaseOrderLineRequest(planLineId, 19m, 5000m, null, null, 12, "delivery")],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])])));

        // PlanRevision cannot delete line or reduce below GeneralIssuedQty (12)
        var rev = await _plans.ReviseAsync(plan.Code);
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _plans.UpdateAsync(rev.Code,
            new UpdatePurchasePlanRequest("DA-01", "Try reduce below GeneralIssuedQty",
            [new CreatePurchasePlanLineRequest(
                MaterialCode: "VT-BULONG",
                Quantity: 11m,
                SourcePlanLineId: planLineId)])));

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _plans.UpdateAsync(rev.Code,
            new UpdatePurchasePlanRequest("DA-01", "Try delete issued line", [])));

        // Unapprove reverses wh-general, ProjectInventory, and GeneralIssuedQty
        var unapproved = await _transfers.UnapproveAsync(approved.Id);
        Assert.Equal("pending", unapproved!.Status);

        genBulong = await _db.WarehouseInventories.AsNoTracking()
            .SingleAsync(w => w.WarehouseId == WmsWarehouseIds.General && w.MaterialCode == "VT-BULONG");
        Assert.Equal(100m, genBulong.Qty);

        projBulong = await _db.ProjectInventories.AsNoTracking()
            .SingleAsync(p => p.ProjectCode == "DA-01" && p.MaterialCode == "VT-BULONG");
        Assert.Equal(0m, projBulong.ActualInventoryQty);

        var lineAfterUnapprove = await _db.PurchasePlanLines.AsNoTracking().SingleAsync(l => l.Id == planLineId);
        Assert.Equal(0m, lineAfterUnapprove.GeneralIssuedQty);
        Assert.Equal(30m, lineAfterUnapprove.RemainingOrderableQty);
    }

    [Fact]
    public async Task DirectProcurement_IssueFromGeneralWarehouse_IsRejectedOnImportCreateAndFromPo()
    {
        var plan = await SeedApprovedPlanAsync("DA-01", PurchasePlanKinds.Plan, "VT-BULONG", qty: 10m);
        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new CreatePurchaseOrderLineRequest(plan.Lines.Single().Id, 10m, 2000m, null, null, 12, "delivery")],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));
        await _orders.ApproveAsync(po.Code);
        await _orders.PlaceAsync(po.Code);

        await Assert.ThrowsAsync<DomainRuleException>(() => _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "NCC", "REF-1", 2000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 1m, "Cái", 2000m)],
            "Admin", "", "", true, "DA-01", IssueFromGeneralWarehouse: true)));

        await Assert.ThrowsAsync<DomainRuleException>(() => _imports.CreateDraftFromPurchaseOrderAsync(
            po.Code,
            new CreateImportFromPoRequest(IsDirectProcurement: true, IssueFromGeneralWarehouse: true)));
    }

    // ---------- [4] Company Availability & Unified Plan Lines Picker ----------

    [Fact]
    public async Task CrossScreenAvailability_And_UnifiedPlanLinesPicker_WorkForBothScopesAndIncludeAdhocMhps()
    {
        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-BULONG", Qty = 40m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.Factory, MaterialCode = "VT-BULONG", Qty = 25m });
        _db.InventoryReservations.AddRange(
            new InventoryReservation { MaterialCode = "VT-BULONG", WarehouseId = WmsWarehouseIds.General, SourceTicketCode = "HOLD-1", ReservedQty = 5m, Status = ReservationStatus.Holding },
            new InventoryReservation { MaterialCode = "VT-BULONG", WarehouseId = WmsWarehouseIds.Factory, SourceTicketCode = "HOLD-2", ReservedQty = 3m, Status = ReservationStatus.Holding });
        await SeedApprovedFactoryImportAsync("NK-FAC-A", "VT-BULONG", 25m, 3500m, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-GEN-A",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow.AddDays(-2),
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-A", MaterialCode = "VT-BULONG", Quantity = 40m, UnitPrice = 2200m }],
        });
        await _db.SaveChangesAsync();

        var stockCtrl = new StockController(_db, _inventory, _user)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: false) },
            },
        };
        var availOk = Assert.IsType<OkObjectResult>((await stockCtrl.CompanyAvailability(CancellationToken.None)).Result);
        var avail = Assert.IsType<List<CompanyStockAvailabilityDto>>(availOk.Value);
        var bulongAvail = Assert.Single(avail, x => x.MaterialCode == "VT-BULONG");
        Assert.Equal(35m, bulongAvail.GeneralAvailableQty);
        Assert.Equal(22m, bulongAvail.FactoryAvailableQty);

        var khmh = await SeedApprovedPlanAsync("DA-01", PurchasePlanKinds.Plan, "VT-BULONG", qty: 15m);
        var mhps = await SeedApprovedPlanAsync("DA-01", PurchasePlanKinds.Adhoc, "VT-BULONG", qty: 10m);

        var access = new ProjectWarehouseAccessService(_db, _user);
        var transfersCtrl = new TransfersController(_transfers, _excel, null!, access, _db, _user, _dashboard)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: true) },
            },
        };

        var generalLinesRes = Assert.IsType<OkObjectResult>((await transfersCtrl.GetProjectPlanLines("DA-01", "general", CancellationToken.None)).Result);
        var generalLines = Assert.IsType<List<FactoryProjectPlanLineDto>>(generalLinesRes.Value);
        Assert.Equal(2, generalLines.Count);
        Assert.Contains(generalLines, l => l.PlanCode == khmh.Code && l.PlanKind == PurchasePlanKinds.Plan);
        Assert.Contains(generalLines, l => l.PlanCode == mhps.Code && l.PlanKind == PurchasePlanKinds.Adhoc);
        Assert.All(generalLines, l =>
        {
            Assert.Equal(35m, l.AvailableQty);
            Assert.Equal(2200m, l.UnitPrice);
        });

        var factoryLinesRes = Assert.IsType<OkObjectResult>((await transfersCtrl.GetProjectPlanLines("DA-01", "factory", CancellationToken.None)).Result);
        var factoryLines = Assert.IsType<List<FactoryProjectPlanLineDto>>(factoryLinesRes.Value);
        Assert.All(factoryLines, l =>
        {
            Assert.Equal(22m, l.AvailableQty);
            Assert.Equal(3500m, l.UnitPrice);
            Assert.Equal(3500m, l.FactoryLatestPrice);
        });
    }

    // ---------- [5] Excel Exports & Kho Tong Report ----------

    [Fact]
    public async Task SingleExportExcel_TwoSheetImportWorkbook_And_CompanyTotalReport_RespectPriceVisibility()
    {
        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-BULONG", Qty = 10m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.Factory, MaterialCode = "VT-BULONG", Qty = 20m });
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-01",
            MaterialCode = "VT-BULONG",
            ActualImportQty = 30m,
            ActualExportQty = 5m, // remaining = 25
        });

        // Approved import to DA-01 with supplier + invoice
        var imp = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-RPT-001",
            TransactionType = TransactionType.Import,
            WarehouseId = "DA-01",
            ProjectCode = "DA-01",
            SupplierName = "Công ty Cơ khí Nam Việt",
            ReferenceCode = "PO-2026-001",
            InvoiceNumber = "HD-001234",
            IsInvoiced = true,
            InvoicedByName = "Kế toán A",
            InvoicedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc),
            CreatedByName = "Kho Test",
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-RPT-001",
                    MaterialCode = "VT-BULONG",
                    Quantity = 30m,
                    UnitPrice = 2000m,
                },
            ],
        };
        var facImport = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-RPT-FAC",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            SupplierName = "Công ty Cơ khí Nam Việt",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-RPT-FAC", MaterialCode = "VT-BULONG", Quantity = 20m, UnitPrice = 3000m }],
        };
        var facTransfer = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "KC-RPT-001",
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.Factory,
            BeneficiaryProjectCode = "DA-01",
            ExportPurpose = FactoryExportPurposes.Manufacture,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "KC-RPT-001", MaterialCode = "VT-BULONG", Quantity = 5m, UnitPrice = 3000m }],
        };
        var exp = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "XK-RPT-001",
            TransactionType = TransactionType.Export,
            WarehouseId = "DA-01",
            ProjectCode = "DA-01",
            Customer = "Khách hàng Dự án 01",
            SoCode = "SO-01",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc),
            CreatedByName = "Thủ kho A",
            Items = [new WarehouseTransactionItem { TicketCode = "XK-RPT-001", MaterialCode = "VT-BULONG", Quantity = 5m, UnitPrice = 2000m }],
        };
        var genImport = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-GEN-RPT",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            SupplierName = "Công ty Cơ khí Nam Việt",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-RPT", MaterialCode = "VT-BULONG", Quantity = 10m, UnitPrice = 1800m }],
        };
        _db.WarehouseTransactions.AddRange(genImport, imp, facImport, facTransfer, exp);
        await _db.SaveChangesAsync();

        // 1. Single Export Excel (NO prices)
        var access = new ProjectWarehouseAccessService(_db, _user);
        var expCtrl = new ExportsController(_exports, _excel, null!, access, _db, _user);
        var expExcelRes = Assert.IsType<FileContentResult>(await expCtrl.ExportSingleExcel(exp.Id.ToString(), CancellationToken.None));
        using (var ms = new MemoryStream(expExcelRes.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var ws = wb.Worksheet(1);
            var cellTexts = ws.CellsUsed().Select(c => c.GetString()).ToList();
            Assert.Contains("PHIẾU XUẤT KHO", cellTexts);
            Assert.Contains("XK-RPT-001", cellTexts);
            Assert.Contains("VT-BULONG", cellTexts);
            Assert.DoesNotContain("Đơn giá", cellTexts);
            Assert.DoesNotContain("Thành tiền", cellTexts);
        }

        // 2. Single-Sheet MISA Import Workbook ("File nhập kho misa", 11 cols with prices / 9 cols without)
        var importDtos = await _imports.ListApprovedForExportAsync(null, null, CancellationToken.None);
        using (var ms = new MemoryStream(_excel.BuildImportWorkbook(importDtos, includePrices: true)))
        using (var wb = new XLWorkbook(ms))
        {
            Assert.Equal(1, wb.Worksheets.Count);
            var ws = wb.Worksheet(1);
            Assert.Equal("File nhập kho misa", ws.Name);
            var headers = Enumerable.Range(1, 11).Select(c => ws.Cell(1, c).GetString()).ToList();
            Assert.Equal(["Ngày", "Phiếu NK", "Nhà cung cấp", "Số hóa đơn", "Tên hàng hóa", "Mã hàng hóa", "ĐVT", "S.LG", "Đơn giá", "Thành tiền", "Công trình"], headers);
        }
        using (var ms = new MemoryStream(_excel.BuildImportWorkbook(importDtos, includePrices: false)))
        using (var wb = new XLWorkbook(ms))
        {
            Assert.Equal(1, wb.Worksheets.Count);
            var ws = wb.Worksheet(1);
            var headers = Enumerable.Range(1, 9).Select(c => ws.Cell(1, c).GetString()).ToList();
            Assert.Equal(["Ngày", "Phiếu NK", "Nhà cung cấp", "Số hóa đơn", "Tên hàng hóa", "Mã hàng hóa", "ĐVT", "S.LG", "Công trình"], headers);
            Assert.DoesNotContain("Đơn giá", headers);
            Assert.DoesNotContain("Thành tiền", headers);
        }

        // 3. Company Total ("Kho tổng") + Price Masking + Accounting Workbook Sheet 4 + Detail metadata
        var reportsAdmin = new WmsReportsController(_reports)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: true) },
            },
        };
        var companyRes = Assert.IsType<OkObjectResult>((await reportsAdmin.CompanyTotal(null, null, CancellationToken.None)).Result);
        var companyRows = Assert.IsType<List<WmsCompanyTotalRowDto>>(companyRes.Value);
        var bulongTotal = Assert.Single(companyRows, r => r.MaterialCode == "VT-BULONG");
        Assert.Equal(10m, bulongTotal.GeneralQty);
        Assert.Equal(30m, bulongTotal.ProjectQty);
        Assert.Equal(15m, bulongTotal.FactoryQty);
        Assert.Equal(55m, bulongTotal.TotalQty);
        Assert.True(bulongTotal.TotalValue > 0m);

        var reportsKeeper = new WmsReportsController(_reports)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: false) },
            },
        };
        var maskedCompanyRes = Assert.IsType<OkObjectResult>((await reportsKeeper.CompanyTotal(null, null, CancellationToken.None)).Result);
        var maskedRows = Assert.IsType<List<WmsCompanyTotalRowDto>>(maskedCompanyRes.Value);
        var maskedBulong = Assert.Single(maskedRows, r => r.MaterialCode == "VT-BULONG");
        Assert.Equal(55m, maskedBulong.TotalQty);
        Assert.Equal(0m, maskedBulong.GeneralValue);
        Assert.Equal(0m, maskedBulong.ProjectValue);
        Assert.Equal(0m, maskedBulong.FactoryValue);
        Assert.Equal(0m, maskedBulong.TotalValue);

        var detailRows = await _reports.GetProjectXntDetailAsync(
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "DA-01", null);
        var nkDetail = Assert.Single(detailRows, r => r.TicketCode == "NK-RPT-001");
        Assert.Equal("Công ty Cơ khí Nam Việt", nkDetail.SupplierName);
        Assert.Equal("HD-001234", nkDetail.InvoiceNumber);

        var kcDetail = Assert.Single(detailRows, r => r.TicketCode == "KC-RPT-001");
        Assert.Equal("che_tao", kcDetail.ExportPurpose);
        Assert.Equal("CHẾ TẠO", kcDetail.ExportPurposeLabel);

        var summary = await _reports.GetAccountingSummaryAsync(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));
        var projSummary = await _reports.GetProjectXntSummaryAsync(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "DA-01", null);
        var accBytes = _reports.BuildAccountingWorkbook(summary, projSummary, detailRows, includeValues: true);
        using (var ms = new MemoryStream(accBytes))
        using (var wb = new XLWorkbook(ms))
        {
            Assert.Equal(4, wb.Worksheets.Count);
            Assert.Equal("Tong hop Kho tong", wb.Worksheet(4).Name);
            var s3Headers = Enumerable.Range(1, 20).Select(c => wb.Worksheet(3).Cell(1, c).GetString()).ToList();
            Assert.Contains("NCC", s3Headers);
            Assert.Contains("Số hóa đơn", s3Headers);
            Assert.Contains("Mục đích xuất", s3Headers);
        }
    }

    // ---------- [6] Invoice Step & DirectProcurement Auth ----------

    [Fact]
    public async Task ImportInvoice_ValidatesApprovedAndNonEmptyNumber_AllowsEditWhenAlreadyInvoiced_AndMasksNonPriceViewer()
    {
        var pending = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "Công ty Cơ khí Nam Việt", "PO-INV-1", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái", 1000m)],
            "Admin", "", "", false, "DA-01"));

        var access = new ProjectWarehouseAccessService(_db, _user);
        var accountantUser = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AccountantRole],
            Permissions = [.. RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AccountantRole)],
        };
        var ctrl = new ImportsController(
            _imports, new ImportExcelService(_db), _excel, null!,
            new FakeFileStorage(), access, _db, accountantUser)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = BuildPrincipal(canViewPrices: true, "wms.imports.invoice", "wms.imports.invoice_confirm"),
                },
            },
        };

        // 1. Pending import cannot update invoice -> BadRequest
        Assert.IsType<BadRequestObjectResult>((await ctrl.UpdateInvoice(
            pending.Id, new UpdateImportInvoiceRequest("HD-001", true), CancellationToken.None)).Result);

        await SeedImportEvidenceAsync(pending.Id);
        await _imports.ApproveAsync(pending.Id);

        // 2. IsInvoiced=true with blank InvoiceNumber -> BadRequest
        Assert.IsType<BadRequestObjectResult>((await ctrl.UpdateInvoice(
            pending.Id, new UpdateImportInvoiceRequest("  ", true), CancellationToken.None)).Result);

        // 3. Valid invoice confirm
        var ok1 = Assert.IsType<OkObjectResult>((await ctrl.UpdateInvoice(
            pending.Id, new UpdateImportInvoiceRequest("HD-2026-0099", true), CancellationToken.None)).Result);
        var dto1 = Assert.IsType<ImportDto>(ok1.Value);
        Assert.True(dto1.IsInvoiced);
        Assert.Equal("HD-2026-0099", dto1.InvoiceNumber);
        Assert.NotNull(dto1.InvoicedAt);
        Assert.Equal(accountantUser.Name, dto1.InvoicedBy);

        // 4. Edit InvoiceNumber again after already IsInvoiced == true
        var ok2 = Assert.IsType<OkObjectResult>((await ctrl.UpdateInvoice(
            pending.Id, new UpdateImportInvoiceRequest("HD-2026-0100", true), CancellationToken.None)).Result);
        var dto2 = Assert.IsType<ImportDto>(ok2.Value);
        Assert.Equal("HD-2026-0100", dto2.InvoiceNumber);
        Assert.True(dto2.IsInvoiced);

        // 5. Filter ExportExcel by isInvoiced=true & invoiceNumber search
        var exportFile = Assert.IsType<FileContentResult>(await ctrl.ExportExcel(
            null, null, search: "HD-2026-0100", isInvoiced: true, ct: CancellationToken.None));
        using var ms = new MemoryStream(exportFile.FileContents);
        using var wb = new XLWorkbook(ms);
        Assert.Equal("HD-2026-0100", wb.Worksheet(1).Cell(2, 4).GetString());
        Assert.Equal(1, wb.Worksheet(1).RowsUsed().Count() - 1);
    }

    private ImportsController BuildInvoiceController(params string[] permissions)
    {
        var actor = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AccountantRole],
            Permissions = [.. permissions],
        };
        return new ImportsController(
            _imports, new ImportExcelService(_db), _excel, null!,
            new FakeFileStorage(), new ProjectWarehouseAccessService(_db, actor), _db, actor)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = BuildPrincipal(canViewPrices: true, permissions),
                },
            },
        };
    }

    [Fact]
    public async Task ImportInvoice_SplitPermission_InvoiceNumberOnly_AllowsDraftNumberEditAndBlocksConfirmOrPostConfirmEdit()
    {
        var method = typeof(ImportsController).GetMethod(
            nameof(ImportsController.UpdateInvoice),
            BindingFlags.Instance | BindingFlags.Public);
        var anyAttr = method?.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(anyAttr);
        Assert.Equal(
            PermissionPolicies.AnyName("wms.imports.invoice", "wms.imports.invoice_confirm"),
            anyAttr.Policy);

        var created = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "Công ty Cơ khí Nam Việt", "PO-INV-SPLIT-1", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái", 1000m)],
            "Admin", "", "", false, "DA-01"));
        await SeedImportEvidenceAsync(created.Id);
        await _imports.ApproveAsync(created.Id);

        var invoiceOnlyCtrl = BuildInvoiceController("wms.imports.invoice");
        var confirmOnlyCtrl = BuildInvoiceController("wms.imports.invoice_confirm");

        // 1. Save InvoiceNumber with IsInvoiced = false -> 200 OK, IsInvoiced == false
        var saveRes = Assert.IsType<OkObjectResult>((await invoiceOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-SPLIT-01", false), CancellationToken.None)).Result);
        var savedDto = Assert.IsType<ImportDto>(saveRes.Value);
        Assert.Equal("HD-SPLIT-01", savedDto.InvoiceNumber);
        Assert.False(savedDto.IsInvoiced);

        // Edit InvoiceNumber with IsInvoiced = null -> 200 OK, IsInvoiced remains false
        var editRes = Assert.IsType<OkObjectResult>((await invoiceOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-SPLIT-02", null), CancellationToken.None)).Result);
        var editedDto = Assert.IsType<ImportDto>(editRes.Value);
        Assert.Equal("HD-SPLIT-02", editedDto.InvoiceNumber);
        Assert.False(editedDto.IsInvoiced);

        // 2. Attempting IsInvoiced = true without wms.imports.invoice_confirm -> 403 ForbidResult
        Assert.IsType<ForbidResult>((await invoiceOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-SPLIT-02", true), CancellationToken.None)).Result);

        // 3. Another user confirms IsInvoiced = true -> invoice-only user can no longer change InvoiceNumber -> 403 ForbidResult
        var confirmRes = Assert.IsType<OkObjectResult>((await confirmOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest(null, true), CancellationToken.None)).Result);
        Assert.True(Assert.IsType<ImportDto>(confirmRes.Value).IsInvoiced);

        Assert.IsType<ForbidResult>((await invoiceOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-SPLIT-99", null), CancellationToken.None)).Result);
        Assert.IsType<ForbidResult>((await invoiceOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-SPLIT-99", true), CancellationToken.None)).Result);
    }

    [Fact]
    public async Task ImportInvoice_SplitPermission_InvoiceConfirmOnly_AllowsConfirmAndUnconfirmAndBlocksNumberEdits()
    {
        var created = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "Công ty Cơ khí Nam Việt", "PO-INV-SPLIT-2", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái", 1000m)],
            "Admin", "", "", false, "DA-01"));
        await SeedImportEvidenceAsync(created.Id);
        await _imports.ApproveAsync(created.Id);

        var invoiceOnlyCtrl = BuildInvoiceController("wms.imports.invoice");
        var confirmOnlyCtrl = BuildInvoiceController("wms.imports.invoice_confirm");

        // 1. Confirming when existing InvoiceNumber is empty -> 400 BadRequestObjectResult
        Assert.IsType<BadRequestObjectResult>((await confirmOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest(null, true), CancellationToken.None)).Result);

        // 2. Trying to edit InvoiceNumber to a new value without wms.imports.invoice -> 403 ForbidResult
        Assert.IsType<ForbidResult>((await confirmOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-CONF-NEW", true), CancellationToken.None)).Result);

        // Set InvoiceNumber via invoice-only user
        Assert.IsType<OkObjectResult>((await invoiceOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-CONF-001", false), CancellationToken.None)).Result);

        Assert.IsType<ForbidResult>((await confirmOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-CONF-CHANGED", true), CancellationToken.None)).Result);

        // 3. Confirm IsInvoiced = true when passing null (uses existing InvoiceNumber) -> 200 OK
        var confirmNullRes = Assert.IsType<OkObjectResult>((await confirmOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest(null, true), CancellationToken.None)).Result);
        var confirmedNullDto = Assert.IsType<ImportDto>(confirmNullRes.Value);
        Assert.True(confirmedNullDto.IsInvoiced);
        Assert.Equal("HD-CONF-001", confirmedNullDto.InvoiceNumber);
        Assert.NotNull(confirmedNullDto.InvoicedAt);

        // 4. Unconfirm IsInvoiced = false (preserving existing InvoiceNumber) -> 200 OK
        var unconfirmRes = Assert.IsType<OkObjectResult>((await confirmOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest(null, false), CancellationToken.None)).Result);
        var unconfirmedDto = Assert.IsType<ImportDto>(unconfirmRes.Value);
        Assert.False(unconfirmedDto.IsInvoiced);
        Assert.Equal("HD-CONF-001", unconfirmedDto.InvoiceNumber);
        Assert.Null(unconfirmedDto.InvoicedAt);
        Assert.Null(unconfirmedDto.InvoicedBy);

        // 5. Confirm IsInvoiced = true when passing exact same InvoiceNumber -> 200 OK
        var confirmSameRes = Assert.IsType<OkObjectResult>((await confirmOnlyCtrl.UpdateInvoice(
            created.Id, new UpdateImportInvoiceRequest("HD-CONF-001", true), CancellationToken.None)).Result);
        var confirmedSameDto = Assert.IsType<ImportDto>(confirmSameRes.Value);
        Assert.True(confirmedSameDto.IsInvoiced);
        Assert.Equal("HD-CONF-001", confirmedSameDto.InvoiceNumber);
    }

    [Fact]
    public async Task ImportsController_DirectProcurementAuth_AllowsWmsExportsPermsForDirectOnly_AndForbidsNonDirectImports()
    {
        // Seed one non-direct import and one direct-procurement import
        var regularImport = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "Công ty Cơ khí Nam Việt", "PO-REG-1", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái", 1000m)],
            "Admin", "", "", IsDirectProcurement: false, Project: "DA-01"));

        var directImport = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "Công ty Cơ khí Nam Việt", "PO-DIR-1", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái", 1000m)],
            "Admin", "", "", IsDirectProcurement: true, Project: "DA-01"));

        var exportPermsOnlyUser = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.PmRole],
            Permissions = ["wms.exports.approve", "wms.exports.unapprove", "wms.exports.update"],
        };
        var access = new ProjectWarehouseAccessService(_db, exportPermsOnlyUser);
        var ctrl = new ImportsController(
            _imports, new ImportExcelService(_db), _excel, null!,
            new FakeFileStorage(), access, _db, exportPermsOnlyUser)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = BuildPrincipal(
                        canViewPrices: false,
                        "wms.exports.approve",
                        "wms.exports.unapprove",
                        "wms.exports.update"),
                },
            },
        };

        // Regular (IsDirectProcurement == false) MUST return ForbidResult on all 5 endpoints!
        Assert.IsType<ForbidResult>((await ctrl.UpdateReceiptEvaluation(
            regularImport.Id, new UpdateImportReceiptEvaluationRequest("Đạt"), CancellationToken.None)).Result);

        await using (var ms = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
        {
            var formFile = new FormFile(ms, 0, ms.Length, "file", "test.jpg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg",
            };
            Assert.IsType<ForbidResult>((await ctrl.UploadAttachment(
                regularImport.Id, formFile, "photo", CancellationToken.None)).Result);
        }

        Assert.IsType<ForbidResult>(await ctrl.DeleteAttachment(
            regularImport.Id, Guid.NewGuid(), CancellationToken.None));
        Assert.IsType<ForbidResult>((await ctrl.Approve(
            regularImport.Id, null, CancellationToken.None)).Result);
        Assert.IsType<ForbidResult>((await ctrl.Unapprove(
            regularImport.Id, CancellationToken.None)).Result);

        // DirectProcurement (IsDirectProcurement == true) MUST be ALLOWED with wms.exports.*!
        var evalRes = Assert.IsType<OkObjectResult>((await ctrl.UpdateReceiptEvaluation(
            directImport.Id, new UpdateImportReceiptEvaluationRequest("Đạt yêu cầu"), CancellationToken.None)).Result);
        Assert.Equal("Đạt yêu cầu", Assert.IsType<ImportDto>(evalRes.Value).ReceiptEvaluation);

        ImportAttachmentDto uploadedPhoto;
        await using (var ms = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
        {
            var formFile = new FormFile(ms, 0, ms.Length, "file", "direct-photo.jpg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg",
            };
            var upRes = Assert.IsType<OkObjectResult>((await ctrl.UploadAttachment(
                directImport.Id, formFile, "photo", CancellationToken.None)).Result);
            uploadedPhoto = Assert.IsType<ImportAttachmentDto>(upRes.Value);
        }

        await using (var msDoc = new MemoryStream([0x25, 0x50, 0x44, 0x46]))
        {
            var docFile = new FormFile(msDoc, 0, msDoc.Length, "file", "direct-doc.pdf")
            {
                Headers = new HeaderDictionary(),
                ContentType = "application/pdf",
            };
            Assert.IsType<OkObjectResult>((await ctrl.UploadAttachment(
                directImport.Id, docFile, "document", CancellationToken.None)).Result);
        }

        var approveRes = Assert.IsType<OkObjectResult>((await ctrl.Approve(
            directImport.Id, null, CancellationToken.None)).Result);
        var approvedDirect = Assert.IsType<ImportDto>(approveRes.Value);
        Assert.Equal("approved", approvedDirect.Status);
        Assert.Equal(0m, approvedDirect.TotalValue); // price masked because canViewPrices == false

        var unapproveRes = Assert.IsType<OkObjectResult>((await ctrl.Unapprove(
            directImport.Id, CancellationToken.None)).Result);
        Assert.Equal("pending", Assert.IsType<ImportDto>(unapproveRes.Value).Status);

        Assert.IsType<NoContentResult>(await ctrl.DeleteAttachment(
            directImport.Id, uploadedPhoto.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ExportAccountingWorkbook_WithProjectFilter_KeepsSheet4CompanyTotalUnfilteredAcrossAllProjects()
    {
        var approvedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-F-GEN",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = approvedAt,
                CreatedAt = approvedAt,
                Items = [new WarehouseTransactionItem { TicketCode = "NK-F-GEN", MaterialCode = "VT-BULONG", Quantity = 10m, UnitPrice = 1800m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-F-FAC",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = approvedAt,
                CreatedAt = approvedAt,
                Items = [new WarehouseTransactionItem { TicketCode = "NK-F-FAC", MaterialCode = "VT-BULONG", Quantity = 15m, UnitPrice = 3000m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-F-DA01",
                TransactionType = TransactionType.Import,
                WarehouseId = "DA-01",
                ProjectCode = "DA-01",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = approvedAt,
                CreatedAt = approvedAt,
                Items = [new WarehouseTransactionItem { TicketCode = "NK-F-DA01", MaterialCode = "VT-BULONG", Quantity = 20m, UnitPrice = 2000m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-F-DA02",
                TransactionType = TransactionType.Import,
                WarehouseId = "DA-02",
                ProjectCode = "DA-02",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = approvedAt,
                CreatedAt = approvedAt,
                Items = [new WarehouseTransactionItem { TicketCode = "NK-F-DA02", MaterialCode = "VT-BULONG", Quantity = 30m, UnitPrice = 2500m }],
            });
        await _db.SaveChangesAsync();

        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 31);

        var adminCtrl = new WmsReportsController(_reports)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: true) },
            },
        };

        var adminFile = Assert.IsType<FileContentResult>(
            await adminCtrl.ExportAccountingWorkbook(from, to, projectCode: "DA-01", sourceType: null, ct: CancellationToken.None));
        using (var ms = new MemoryStream(adminFile.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            // Sheet 2 & Sheet 3 remain filtered to DA-01 only
            var s2 = wb.Worksheet(2);
            Assert.Equal("DA-01", s2.Cell(2, 1).GetString());
            Assert.Equal(1, s2.RowsUsed().Count() - 1);

            var s3 = wb.Worksheet(3);
            Assert.Equal("DA-01", s3.Cell(2, 1).GetString());
            Assert.Equal(1, s3.RowsUsed().Count() - 1);

            // Sheet 4 ("Tong hop Kho tong") aggregates ALL projects (DA-01 20 + DA-02 30 = 50)
            var s4 = wb.Worksheet(4);
            Assert.Equal("Tong hop Kho tong", s4.Name);
            Assert.Equal("VT-BULONG", s4.Cell(2, 1).GetString());
            Assert.Equal(10m, s4.Cell(2, 4).GetValue<decimal>());   // SL Kho tồn
            Assert.Equal(18_000m, s4.Cell(2, 5).GetValue<decimal>()); // GT Kho tồn
            Assert.Equal(50m, s4.Cell(2, 6).GetValue<decimal>());   // SL Kho dự án (20 + 30)
            Assert.Equal(115_000m, s4.Cell(2, 7).GetValue<decimal>()); // GT Kho dự án (40k + 75k)
            Assert.Equal(15m, s4.Cell(2, 8).GetValue<decimal>());   // SL Kho vật tư phụ
            Assert.Equal(45_000m, s4.Cell(2, 9).GetValue<decimal>()); // GT Kho vật tư phụ
            Assert.Equal(75m, s4.Cell(2, 10).GetValue<decimal>());  // Tổng SL Kho tổng
            Assert.Equal(178_000m, s4.Cell(2, 11).GetValue<decimal>()); // Tổng GT Kho tổng
        }

        // Non-price viewer sees unfiltered quantities without value columns
        var keeperCtrl = new WmsReportsController(_reports)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: false) },
            },
        };
        var keeperFile = Assert.IsType<FileContentResult>(
            await keeperCtrl.ExportAccountingWorkbook(from, to, projectCode: "DA-01", sourceType: null, ct: CancellationToken.None));
        using (var ms = new MemoryStream(keeperFile.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var s4 = wb.Worksheet(4);
            var headers = Enumerable.Range(1, 12).Select(c => s4.Cell(1, c).GetString()).ToList();
            Assert.DoesNotContain("GT Kho tồn", headers);
            Assert.DoesNotContain("Tổng GT Kho tổng", headers);
            Assert.Equal(50m, s4.Cell(2, 5).GetValue<decimal>()); // SL Kho dự án
            Assert.Equal(75m, s4.Cell(2, 7).GetValue<decimal>()); // Tổng SL Kho tổng
        }
    }

    [Fact]
    public async Task TransfersController_MasksPricesForWarehouseKeeperEvenWithMisassignedClaim_AndRevealsForAccountantAndAdmin()
    {
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "VT-BULONG",
            Qty = 100m,
        });
        await SeedApprovedFactoryImportAsync(
            "NK-FAC-MASK", "VT-BULONG", 100m, 5000m, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        var keeperUser = new FakeCurrentUser
        {
            Id = Guid.Parse("bbbbbbbb-cccc-dddd-eeee-ffffffffffff"),
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions =
            [
                PriceVisibility.Permission, // mis-assigned claim MUST still be ignored for WarehouseRole
                "wms.transfers.view:all",
                "wms.transfers.create",
                "wms.transfers.approve",
            ],
        };
        _db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-01",
            UserId = keeperUser.Id,
            DisplayName = keeperUser.Name,
        });
        await _db.SaveChangesAsync();

        var keeperPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, RolePermissionTemplates.WarehouseRole),
            new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission),
            new Claim(PermissionCatalog.ClaimType, "wms.transfers.view:all"),
            new Claim(PermissionCatalog.ClaimType, "wms.transfers.create"),
            new Claim(PermissionCatalog.ClaimType, "wms.transfers.approve"),
        ], "Test"));

        var keeperCtrl = new TransfersController(
            _transfers,
            _excel,
            new CreateTransferValidator(),
            new ProjectWarehouseAccessService(_db, keeperUser),
            _db,
            keeperUser,
            _dashboard)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = keeperPrincipal },
            },
        };

        var createRes = Assert.IsType<OkObjectResult>((await keeperCtrl.Create(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "draft", keeperUser.Name, "", null, "DA-01",
            IsFactoryDirectIssue: false, ExportPurpose: FactoryExportPurposes.Manufacture), CancellationToken.None)).Result);
        var created = Assert.IsType<TransferDto>(createRes.Value);
        Assert.Equal(0m, created.TotalAmount);
        Assert.All(created.Items, i =>
        {
            Assert.Equal(0m, i.UnitPrice);
            Assert.Equal(0m, i.TotalAmount);
        });

        var updateRes = Assert.IsType<OkObjectResult>((await keeperCtrl.Update(created.Id, new CreateTransferDto(
            created.VoucherCode, "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "draft", keeperUser.Name, "Cập nhật", null, "DA-01",
            IsFactoryDirectIssue: false, ExportPurpose: FactoryExportPurposes.Manufacture), CancellationToken.None)).Result);
        Assert.Equal(0m, Assert.IsType<TransferDto>(updateRes.Value).TotalAmount);

        var submitRes = Assert.IsType<OkObjectResult>((await keeperCtrl.Submit(created.Id, CancellationToken.None)).Result);
        Assert.Equal(0m, Assert.IsType<TransferDto>(submitRes.Value).TotalAmount);

        var approveRes = Assert.IsType<OkObjectResult>((await keeperCtrl.Approve(created.Id, CancellationToken.None)).Result);
        var keeperApproved = Assert.IsType<TransferDto>(approveRes.Value);
        Assert.Equal("approved", keeperApproved.Status);
        Assert.Equal(0m, keeperApproved.TotalAmount);
        Assert.All(keeperApproved.Items, i =>
        {
            Assert.Equal(0m, i.UnitPrice);
            Assert.Equal(0m, i.TotalAmount);
        });

        var keeperListRes = Assert.IsType<OkObjectResult>((await keeperCtrl.List(null, null, CancellationToken.None)).Result);
        var keeperList = Assert.IsType<List<TransferDto>>(keeperListRes.Value);
        Assert.All(keeperList, t =>
        {
            Assert.Equal(0m, t.TotalAmount);
            Assert.All(t.Items, i =>
            {
                Assert.Equal(0m, i.UnitPrice);
                Assert.Equal(0m, i.TotalAmount);
            });
        });

        var keeperGetRes = Assert.IsType<OkObjectResult>((await keeperCtrl.GetById(created.Id, CancellationToken.None)).Result);
        var keeperGet = Assert.IsType<TransferDto>(keeperGetRes.Value);
        Assert.Equal(0m, keeperGet.TotalAmount);
        Assert.Equal(0m, Assert.Single(keeperGet.Items).UnitPrice);
        Assert.Equal(0m, Assert.Single(keeperGet.Items).TotalAmount);

        // Accountant WITH wms.prices.view sees full unit & line prices on List & GetById
        var accountantUser = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AccountantRole],
            Permissions = [.. RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AccountantRole)],
        };
        var accountantCtrl = new TransfersController(
            _transfers,
            _excel,
            new CreateTransferValidator(),
            new ProjectWarehouseAccessService(_db, accountantUser),
            _db,
            accountantUser,
            _dashboard)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, RolePermissionTemplates.AccountantRole),
                        new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission),
                        new Claim(PermissionCatalog.ClaimType, "wms.transfers.view:all"),
                    ], "Test")),
                },
            },
        };

        var accListRes = Assert.IsType<OkObjectResult>((await accountantCtrl.List(null, null, CancellationToken.None)).Result);
        var accRow = Assert.Single(Assert.IsType<List<TransferDto>>(accListRes.Value), r => r.Id == created.Id);
        Assert.Equal(50_000m, accRow.TotalAmount);
        Assert.Equal(5000m, Assert.Single(accRow.Items).UnitPrice);
        Assert.Equal(50_000m, Assert.Single(accRow.Items).TotalAmount);

        var accGetRes = Assert.IsType<OkObjectResult>((await accountantCtrl.GetById(created.Id, CancellationToken.None)).Result);
        var accGet = Assert.IsType<TransferDto>(accGetRes.Value);
        Assert.Equal(50_000m, accGet.TotalAmount);
        Assert.Equal(5000m, Assert.Single(accGet.Items).UnitPrice);

        // Admin sees full prices on GetById & Unapprove
        var adminCtrl = new TransfersController(
            _transfers,
            _excel,
            new CreateTransferValidator(),
            new ProjectWarehouseAccessService(_db, _user),
            _db,
            _user,
            _dashboard)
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
        var adminGetRes = Assert.IsType<OkObjectResult>((await adminCtrl.GetById(created.Id, CancellationToken.None)).Result);
        var adminGet = Assert.IsType<TransferDto>(adminGetRes.Value);
        Assert.Equal(50_000m, adminGet.TotalAmount);
        Assert.Equal(5000m, Assert.Single(adminGet.Items).UnitPrice);

        var unapproveRes = Assert.IsType<OkObjectResult>((await adminCtrl.Unapprove(created.Id, CancellationToken.None)).Result);
        var adminUnapproved = Assert.IsType<TransferDto>(unapproveRes.Value);
        Assert.Equal("pending", adminUnapproved.Status);
        Assert.Equal(50_000m, adminUnapproved.TotalAmount);
    }

    [Fact]
    public async Task ImportsController_EvidenceApproveParity_AllowsApprovePermsWithinScope_AndBlocksExportsApproveOnRegularImports()
    {
        var regularImport = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "Công ty Cơ khí Nam Việt", "PO-PAR-REG", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái", 1000m)],
            "Admin", "", "", IsDirectProcurement: false, Project: "DA-01"));

        var directImport = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "Công ty Cơ khí Nam Việt", "PO-PAR-DIR", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái", 1000m)],
            "Admin", "", "", IsDirectProcurement: true, Project: "DA-01"));

        // 1. User with ONLY wms.imports.approve (no wms.imports.update) CAN manage evidence on regular imports
        var importApproverOnly = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.PmRole],
            Permissions = ["wms.imports.approve"],
        };
        var importApproverCtrl = new ImportsController(
            _imports, new ImportExcelService(_db), _excel, null!,
            new FakeFileStorage(), new ProjectWarehouseAccessService(_db, importApproverOnly), _db, importApproverOnly)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = BuildPrincipal(canViewPrices: false, "wms.imports.approve"),
                },
            },
        };

        var regEvalRes = Assert.IsType<OkObjectResult>((await importApproverCtrl.UpdateReceiptEvaluation(
            regularImport.Id, new UpdateImportReceiptEvaluationRequest("Đủ số lượng"), CancellationToken.None)).Result);
        Assert.Equal("Đủ số lượng", Assert.IsType<ImportDto>(regEvalRes.Value).ReceiptEvaluation);

        ImportAttachmentDto regUploaded;
        await using (var ms = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
        {
            var file = new FormFile(ms, 0, ms.Length, "file", "ev.jpg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg",
            };
            var upRes = Assert.IsType<OkObjectResult>((await importApproverCtrl.UploadAttachment(
                regularImport.Id, file, "photo", CancellationToken.None)).Result);
            regUploaded = Assert.IsType<ImportAttachmentDto>(upRes.Value);
        }
        Assert.IsType<NoContentResult>(await importApproverCtrl.DeleteAttachment(
            regularImport.Id, regUploaded.Id, CancellationToken.None));

        // 2. User with ONLY wms.exports.approve (no wms.exports.update, no wms.imports.*) MUST be Forbidden on regular imports,
        //    but ALLOWED on DirectProcurement imports
        var exportApproverOnly = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.PmRole],
            Permissions = ["wms.exports.approve"],
        };
        var exportApproverCtrl = new ImportsController(
            _imports, new ImportExcelService(_db), _excel, null!,
            new FakeFileStorage(), new ProjectWarehouseAccessService(_db, exportApproverOnly), _db, exportApproverOnly)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = BuildPrincipal(canViewPrices: false, "wms.exports.approve"),
                },
            },
        };

        Assert.IsType<ForbidResult>((await exportApproverCtrl.UpdateReceiptEvaluation(
            regularImport.Id, new UpdateImportReceiptEvaluationRequest("Blocked"), CancellationToken.None)).Result);
        await using (var ms = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
        {
            var file = new FormFile(ms, 0, ms.Length, "file", "blocked.jpg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg",
            };
            Assert.IsType<ForbidResult>((await exportApproverCtrl.UploadAttachment(
                regularImport.Id, file, "photo", CancellationToken.None)).Result);
        }
        Assert.IsType<ForbidResult>(await exportApproverCtrl.DeleteAttachment(
            regularImport.Id, Guid.NewGuid(), CancellationToken.None));

        var dirEvalRes = Assert.IsType<OkObjectResult>((await exportApproverCtrl.UpdateReceiptEvaluation(
            directImport.Id, new UpdateImportReceiptEvaluationRequest("Đạt trực tiếp"), CancellationToken.None)).Result);
        Assert.Equal("Đạt trực tiếp", Assert.IsType<ImportDto>(dirEvalRes.Value).ReceiptEvaluation);

        ImportAttachmentDto dirUploaded;
        await using (var ms = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]))
        {
            var file = new FormFile(ms, 0, ms.Length, "file", "direct.jpg")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/jpeg",
            };
            var upRes = Assert.IsType<OkObjectResult>((await exportApproverCtrl.UploadAttachment(
                directImport.Id, file, "photo", CancellationToken.None)).Result);
            dirUploaded = Assert.IsType<ImportAttachmentDto>(upRes.Value);
        }
        Assert.IsType<NoContentResult>(await exportApproverCtrl.DeleteAttachment(
            directImport.Id, dirUploaded.Id, CancellationToken.None));
    }
}
