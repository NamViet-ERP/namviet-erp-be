using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Warehouse;

public sealed class Wave2TransferPricingAndDirectIssueTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly InventoryDomainService _inventory;
    private readonly TransferApplicationService _transfers;
    private readonly ExportApplicationService _exports;
    private readonly WmsReportService _reports;
    private readonly FakeCurrentUser _user = new()
    {
        Roles = [RolePermissionTemplates.AdminRole],
        Permissions = [.. PermissionCatalog.All],
    };

    public Wave2TransferPricingAndDirectIssueTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"wave2-tr-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _inventory = new InventoryDomainService(_db);
        var freeze = new StocktakeFreezeGuard(_db);
        _transfers = new TransferApplicationService(_db, _inventory, freeze, _user);
        _exports = new ExportApplicationService(
            _db, _inventory, freeze, _user, new FakeWmsCatalogQueryService(), null!);
        _reports = new WmsReportService(_db);

        SeedBaseline();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Dispose();
    }

    private void SeedBaseline()
    {
        _db.WmsSettings.AddRange(
            new WmsSetting { Key = WmsSettingsKeys.GeneralWarehouseId, Value = WmsWarehouseIds.General },
            new WmsSetting { Key = WmsSettingsKeys.FactoryWarehouseId, Value = WmsWarehouseIds.Factory });
        _db.WmsWarehouses.AddRange(
            new WmsWarehouse { Id = WmsWarehouseIds.General, Code = "KHO-TONG", Name = "Kho tồn", Group = "Kho tồn", Status = "active" },
            new WmsWarehouse { Id = WmsWarehouseIds.Factory, Code = "KHO-NHA-MAY", Name = "Kho vật tư phụ", Group = "Kho vật tư phụ", Status = "active" });
        _db.Projects.AddRange(
            new Project { ProjectCode = "DA-A", ProjectName = "Dự án A", PmName = "PM A", StartDate = new DateOnly(2026, 1, 1), Status = ProjectStatus.Active },
            new Project { ProjectCode = "DA-B", ProjectName = "Dự án B", PmName = "PM B", StartDate = new DateOnly(2026, 1, 1), Status = ProjectStatus.Active });
        _db.MaterialCategories.Add(new MaterialCategory { Id = 1, Code = "CAT-1", Name = "Thép", Level = 1 });
        _db.Materials.AddRange(
            new Material { MaterialCode = "THEP-TAM", MaterialName = "Thép tấm 10mm", CategoryId = 1, Unit = "Tấm", IsActive = true },
            new Material { MaterialCode = "VT-BULONG", MaterialName = "Bu lông M12", CategoryId = 1, Unit = "Cái", IsActive = true });
        _db.SaveChanges();
    }

    // ---------- A.6: Raw (UnitPrice, KgPerUnit) & Fixing Zero-Price Transfers ----------

    [Fact]
    public async Task A6_FactoryAndGeneralTransfers_PreserveRawUnitPriceAndKgPerUnitWithoutPremultiply()
    {
        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.Factory, MaterialCode = "THEP-TAM", Qty = 20m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "THEP-TAM", Qty = 20m });

        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-FAC-KG",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "NK-FAC-KG",
                        MaterialCode = "THEP-TAM",
                        Quantity = 20m,
                        UnitPrice = 20_000m,
                        KgPerUnit = 50m,
                    },
                ],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "NK-GEN-KG",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "NK-GEN-KG",
                        MaterialCode = "THEP-TAM",
                        Quantity = 20m,
                        UnitPrice = 22_000m,
                        KgPerUnit = 50m,
                    },
                ],
            });
        await _db.SaveChangesAsync();

        var facTransfer = await _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("THEP-TAM", "THEP-TAM", "Thép tấm 10mm", 2m, "Tấm")],
            "approved", "Admin", "Xuất thép", null, "DA-A",
            IsFactoryDirectIssue: true, ExportPurpose: FactoryExportPurposes.Manufacture));

        var facLine = Assert.Single(facTransfer.Items);
        Assert.Equal(20_000m, facLine.UnitPrice);
        Assert.Equal(50m, facLine.KgPerUnit);
        Assert.Equal(2_000_000m, facLine.TotalAmount); // 2 * 50 * 20,000
        Assert.Equal(2_000_000m, facTransfer.TotalAmount);

        var genTransfer = await _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.General, "",
            [new TransferItemDto("THEP-TAM", "THEP-TAM", "Thép tấm 10mm", 3m, "Tấm")],
            "approved", "Admin", "Chuyển Kho tồn -> DA-A", null, "DA-A"));

        var genLine = Assert.Single(genTransfer.Items);
        Assert.Equal(22_000m, genLine.UnitPrice);
        Assert.Equal(50m, genLine.KgPerUnit);
        Assert.Equal(3_300_000m, genLine.TotalAmount); // 3 * 50 * 22,000
    }

    [Fact]
    public async Task A6_CrossProjectAndReturnToGeneral_FixZeroPriceBug_AndPreserveFifoWithoutDoubleMultiply()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-A",
            MaterialCode = "THEP-TAM",
            ActualImportQty = 10m,
        });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-DAA-1",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-A",
            BeneficiaryProjectCode = "DA-A",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-DAA-1",
                    MaterialCode = "THEP-TAM",
                    Quantity = 10m,
                    UnitPrice = 25_000m,
                    KgPerUnit = 40m,
                },
            ],
        });
        await _db.SaveChangesAsync();

        // 1. Cross-project DA-A -> DA-B MUST NOT be 0đ
        var cross = await _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", "", "",
            [new TransferItemDto("THEP-TAM", "THEP-TAM", "Thép tấm 10mm", 4m, "Tấm")],
            "approved", "Admin", "Chuyển DA-A sang DA-B", "DA-A", "DA-B"));
        var crossItem = Assert.Single(cross.Items);
        Assert.Equal(25_000m, crossItem.UnitPrice);
        Assert.Equal(40m, crossItem.KgPerUnit);
        Assert.Equal(4_000_000m, crossItem.TotalAmount); // 4 * 40 * 25,000

        // FIFO export from DA-B uses 25,000 * 40 = 1,000,000/Tấm without double-multiplying KgPerUnit
        var fifoPriceOnB = await _inventory.ComputeProjectFifoUnitPriceAsync("DA-B", "THEP-TAM", 2m);
        Assert.Equal(1_000_000m, fifoPriceOnB);

        // 2. Return DA-A -> wh-general MUST NOT be 0đ
        var retGen = await _transfers.CreateAsync(new CreateTransferDto(
            "", "16/12/2026", "", WmsWarehouseIds.General,
            [new TransferItemDto("THEP-TAM", "THEP-TAM", "Thép tấm 10mm", 2m, "Tấm")],
            "approved", "Admin", "Hoàn trả Kho tồn", "DA-A", null));
        var retItem = Assert.Single(retGen.Items);
        Assert.Equal(25_000m, retItem.UnitPrice);
        Assert.Equal(40m, retItem.KgPerUnit);
        Assert.Equal(2_000_000m, retItem.TotalAmount);

        // 3. Fallback when source project has no direct import uses company-wide non-factory latest import
        _db.ProjectInventories.Add(new ProjectInventory { ProjectCode = "DA-B", MaterialCode = "VT-BULONG", ActualImportQty = 5m });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-GEN-FALLBACK",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-GEN-FALLBACK", MaterialCode = "VT-BULONG", Quantity = 10m, UnitPrice = 3_500m }],
        });
        await _db.SaveChangesAsync();

        var retFallback = await _transfers.CreateAsync(new CreateTransferDto(
            "", "17/12/2026", "", WmsWarehouseIds.General,
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 2m, "Cái")],
            "approved", "Admin", "Hoàn trả fallback", "DA-B", null));
        Assert.Equal(3_500m, Assert.Single(retFallback.Items).UnitPrice);

        // 4. TransfersController masks UnitPrice and TotalAmount for keeper without CanViewPrices
        var keeperUser = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.transfers.view:all", ProjectWarehouseAccessService.OperateAllProjectsPermission],
        };
        var keeperCtrl = new TransfersController(
            _transfers,
            new WmsVoucherExcelExportService(),
            new CreateTransferValidator(),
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
                        new Claim(PermissionCatalog.ClaimType, "wms.transfers.view:all"),
                    ], "Test")),
                },
            },
        };
        var maskedDto = Assert.IsType<TransferDto>(
            Assert.IsType<OkObjectResult>((await keeperCtrl.GetById(cross.Id, CancellationToken.None)).Result).Value);
        Assert.Equal(0m, maskedDto.TotalAmount);
        Assert.Equal(0m, Assert.Single(maskedDto.Items).UnitPrice);
        Assert.Equal(0m, Assert.Single(maskedDto.Items).TotalAmount);
    }

    // ---------- A.7: Cách B Factory Direct Issue & XNT Report Parity ----------

    [Fact]
    public async Task A7_FactoryToProject_CachB_ReportsDirectWithExportPurpose_AndRejectsGeneralDirectIssue()
    {
        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.Factory, MaterialCode = "VT-BULONG", Qty = 50m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-BULONG", Qty = 50m });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-FAC-A7",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-FAC-A7", MaterialCode = "VT-BULONG", Quantity = 50m, UnitPrice = 4_000m }],
        });
        await _db.SaveChangesAsync();

        // Cross-project & General CANNOT set IsFactoryDirectIssue = true
        await Assert.ThrowsAsync<DomainRuleException>(() => _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.General, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 5m, "Cái")],
            "pending", "Admin", "", null, "DA-A", IsFactoryDirectIssue: true)));

        // Legacy payload omitting IsFactoryDirectIssue (false) from wh-factory -> DA-A is auto-normalized to Cách B (true)
        var issued = await _transfers.CreateAsync(new CreateTransferDto(
            "", "15/12/2026", WmsWarehouseIds.Factory, "",
            [new TransferItemDto("VT-BULONG", "VT-BULONG", "Bu lông M12", 10m, "Cái")],
            "approved", "Admin", "Cách B xuất thẳng", null, "DA-A",
            IsFactoryDirectIssue: false, ExportPurpose: FactoryExportPurposes.Installation));

        Assert.True(issued.IsFactoryDirectIssue);
        Assert.Equal("lap_dat", issued.ExportPurpose);
        Assert.Equal("LẮP ĐẶT", issued.ExportPurposeLabel);
        Assert.Equal(40m, await _inventory.GetAvailableQtyAsync(WmsWarehouseIds.Factory, "VT-BULONG"));
        Assert.Null(await _db.ProjectInventories.FirstOrDefaultAsync(pi => pi.ProjectCode == "DA-A" && pi.MaterialCode == "VT-BULONG"));

        // Verify XNT Sheet 2 & Sheet 3 reflect direct balanced Import == Export and ExportPurposeLabel
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var s2 = await _reports.GetProjectXntSummaryAsync(today.AddDays(-30), today.AddDays(1), "DA-A", "direct");
        var s2Row = Assert.Single(s2);
        Assert.Equal(10m, s2Row.ImportQty);
        Assert.Equal(10m, s2Row.ExportQty);
        Assert.Equal(0m, s2Row.ClosingQty);
        Assert.Equal(40_000m, s2Row.ImportValue);
        Assert.Equal(40_000m, s2Row.ExportValue);

        var s3 = await _reports.GetProjectXntDetailAsync(today.AddDays(-30), today.AddDays(1), "DA-A", "direct");
        var s3Row = Assert.Single(s3);
        Assert.Equal("LẮP ĐẶT", s3Row.ExportPurposeLabel);
        Assert.Equal("direct", s3Row.SourceType);

        // Suppress unused field warning
        Assert.NotNull(_exports);
    }
}
