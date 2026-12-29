using System.Reflection;
using System.Security.Claims;
using ClosedXML.Excel;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Warehouse;

public sealed class MaterialSortOrderTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user;
    private readonly MaterialSortOrderService _sortService;

    public MaterialSortOrderTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"material-sort-order-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _user = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [.. PermissionCatalog.All],
        };
        _sortService = new MaterialSortOrderService(_db, _user);
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    // ── Step 1: NaturalStringComparer & MaterialSortOrderPlan ──────────────

    [Fact]
    public void NaturalStringComparer_HandlesNumericRunsLeadingZerosCaseAndHugeNumbers()
    {
        var cmp = NaturalStringComparer.OrdinalIgnoreCase;

        Assert.True(cmp.Compare("TH-2", "TH-10") < 0);
        Assert.True(cmp.Compare("PK2", "PK10") < 0);
        Assert.Equal(0, cmp.Compare("th-02", "TH-02"));

        // Tie-break numerically equal runs by original digit-run length for strict total order
        Assert.True(cmp.Compare("MAT-2", "MAT-02") < 0);
        Assert.True(cmp.Compare("MAT-02", "MAT-2") > 0);
        Assert.True(cmp.Compare("NUM-0", "NUM-000") < 0);

        // 25+ digit numbers without int/long overflow
        Assert.True(cmp.Compare("X-9999999999999999999999999", "X-10000000000000000000000000") < 0);
        Assert.True(cmp.Compare("X-1234567890123456789012344", "X-1234567890123456789012345") < 0);
        Assert.Equal(0, cmp.Compare("X-1234567890123456789012345", "x-1234567890123456789012345"));

        var input = new[] { "TH-10", "TH-2", "TH-02", "TH-1", "TH-20" };
        var sorted = input.OrderBy(x => x, cmp).ToList();
        Assert.Equal(["TH-1", "TH-2", "TH-02", "TH-10", "TH-20"], sorted);
    }

    [Fact]
    public void MaterialSortOrderPlan_LongestPrefixMatchCaseInsensitiveLegacyDisabledUnmatchedAndNonMaterial()
    {
        var plan = new MaterialSortOrderPlan(
        [
            new MaterialSortOrderRule("bao", "Bảo ôn", 1, IsActive: true),
            new MaterialSortOrderRule("TH", "Thép", 2, IsActive: true),
            new MaterialSortOrderRule("BAO-ONG", "Bảo ôn ống", 3, IsActive: true),
            new MaterialSortOrderRule("DISABLED", "Tắt", 4, IsActive: false),
            new MaterialSortOrderRule("PK", "Phụ kiện", 5, IsActive: true),
        ]);

        Assert.True(plan.HasActiveRules);
        Assert.Equal(["BAO", "TH", "BAO-ONG", "PK"], plan.ActiveRules.Select(r => r.Prefix).ToList());

        var rows = new (string? Code, string LineType, string Tag)[]
        {
            ("PK0212", "material", "pk-legacy"),
            ("", "material", "blank-1"),
            ("ZZ-99", "material", "unmatched-99"),
            ("DV-02", "service", "svc-first"),
            ("BAO-ONG-D34", "material", "bao-ong"),
            ("TH-10", "material", "th-10"),
            ("BAO-CACH-NHIET", "material", "bao-other"),
            ("DISABLED-1", "material", "disabled-unmatched"),
            ("CP-01", "expense", "exp-second"),
            (" th-2 ", "material", "th-2"),
            ("ZZ-2", "material", "unmatched-2"),
        };

        var sorted = plan.Sort(
            rows,
            r => r.Code,
            r => MaterialSortOrderPlan.IsNonMaterialLine(r.LineType, r.Code));

        Assert.Equal(
            [
                "bao-other",        // BAO (rank 0)
                "th-2",             // TH (rank 1) natural 2 < 10
                "th-10",            // TH (rank 1)
                "bao-ong",          // BAO-ONG (rank 2, longest-prefix beats BAO!)
                "pk-legacy",        // PK (rank 3, moved to bottom of rules)
                "disabled-unmatched", // unmatched (int.MaxValue - 1), D < Z
                "unmatched-2",      // unmatched, natural 2 < 99
                "unmatched-99",     // unmatched
                "blank-1",          // non-material (int.MaxValue), preserves original relative order
                "svc-first",        // non-material (service), preserves relative order
                "exp-second",       // non-material (expense), preserves relative order
            ],
            sorted.Select(x => x.Tag).ToList());
    }

    [Fact]
    public void MaterialSortOrderPlan_IsNonMaterialLine_DetectsServiceExpenseAndBlank()
    {
        Assert.True(MaterialSortOrderPlan.IsNonMaterialLine("service", "DV-01"));
        Assert.True(MaterialSortOrderPlan.IsNonMaterialLine("EXPENSE", "CP-01"));
        Assert.True(MaterialSortOrderPlan.IsNonMaterialLine("material", null));
        Assert.True(MaterialSortOrderPlan.IsNonMaterialLine("material", "   "));
        Assert.False(MaterialSortOrderPlan.IsNonMaterialLine("material", "TH-01"));
        Assert.False(MaterialSortOrderPlan.IsNonMaterialLine(null, "TH-01"));
    }

    // ── Step 2: MaterialSortOrderService & MaterialSortOrderController ─────

    [Fact]
    public async Task GetSettingsAsync_WhenEmpty_ReturnsEmptyAndDoesNotSeedDb()
    {
        var result = await _sortService.GetSettingsAsync();

        Assert.Empty(result.Rules);
        Assert.Null(result.UpdatedAt);
        Assert.Null(result.UpdatedBy);
        Assert.Equal(0, await _db.WmsSettings.CountAsync());
    }

    [Fact]
    public async Task UpdateSettingsAsync_NormalizesReindexesAndPersists()
    {
        var updated = await _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest(
        [
            new MaterialSortOrderRuleDto(" th ", " Thép kết cấu ", 99, IsActive: true),
            new MaterialSortOrderRuleDto("bao-ong", "Bảo ôn ống", 5, IsActive: true),
            new MaterialSortOrderRuleDto("pk", "Phụ kiện", 1, IsActive: false),
        ]));

        Assert.Equal(3, updated.Rules.Count);
        Assert.Equal("TH", updated.Rules[0].Prefix);
        Assert.Equal("Thép kết cấu", updated.Rules[0].Label);
        Assert.Equal(1, updated.Rules[0].SortOrder);
        Assert.True(updated.Rules[0].IsActive);

        Assert.Equal("BAO-ONG", updated.Rules[1].Prefix);
        Assert.Equal(2, updated.Rules[1].SortOrder);

        Assert.Equal("PK", updated.Rules[2].Prefix);
        Assert.Equal(3, updated.Rules[2].SortOrder);
        Assert.False(updated.Rules[2].IsActive);

        Assert.NotNull(updated.UpdatedAt);
        Assert.Equal("Test Keeper", updated.UpdatedBy);

        var reloaded = await _sortService.GetSettingsAsync();
        Assert.Equal(updated.Rules, reloaded.Rules);
    }

    [Fact]
    public async Task UpdateSettingsAsync_RejectsInvalidInputsAndDuplicates()
    {
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest(
                [new MaterialSortOrderRuleDto("   ", "Empty", 1)])));

        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest(
                [new MaterialSortOrderRuleDto("TH", "   ", 1)])));

        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest(
            [
                new MaterialSortOrderRuleDto("TH", "Thép", 1),
                new MaterialSortOrderRuleDto(" th ", "Thép trùng", 2),
            ])));

        var overLimit = Enumerable.Range(1, 201)
            .Select(i => new MaterialSortOrderRuleDto($"P{i}", $"Nhóm {i}", i))
            .ToList();
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest(overLimit)));
    }

    [Fact]
    public async Task ScanPrefixesAsync_ExtractsPrefixesCountsSamplesSuggestedLabelsAndConfiguredFlag()
    {
        _db.MaterialCategories.AddRange(
            new MaterialCategory { Id = 1, Code = "CAT-1", Name = "Vật tư chính", Level = 1, IsActive = true },
            new MaterialCategory { Id = 2, Code = "GRP-TH", Name = "Thép hình & tấm", Level = 2, ParentId = 1, IsActive = true },
            new MaterialCategory { Id = 3, Code = "GRP-PK", Name = "Phụ kiện đường ống", Level = 2, ParentId = 1, IsActive = true });

        _db.Materials.AddRange(
            new Material { MaterialCode = "TH-TAM-10", MaterialName = "Thép tấm 10", CategoryId = 2, Unit = "tấm", IsActive = true },
            new Material { MaterialCode = "TH-TAM-2", MaterialName = "Thép tấm 2", CategoryId = 2, Unit = "tấm", IsActive = true },
            new Material { MaterialCode = "TH-H200", MaterialName = "Thép H200", CategoryId = 2, Unit = "cây", IsActive = true },
            new Material { MaterialCode = "TH-V50", MaterialName = "Thép V50", CategoryId = 1, Unit = "cây", IsActive = true },
            new Material { MaterialCode = "PK0212", MaterialName = "Phụ kiện 0212", CategoryId = 3, Unit = "cái", IsActive = true },
            new Material { MaterialCode = "PK0005", MaterialName = "Phụ kiện 0005", CategoryId = 3, Unit = "cái", IsActive = true },
            new Material { MaterialCode = "BONG030", MaterialName = "Bông thủy tinh", CategoryId = 1, Unit = "cuộn", IsActive = true },
            new Material { MaterialCode = "INACTIVE-01", MaterialName = "Ngừng dùng", CategoryId = 2, Unit = "cái", IsActive = false },
            new Material { MaterialCode = "DEL-01", MaterialName = "Đã xóa", CategoryId = 2, Unit = "cái", IsActive = true, DeletedAt = DateTime.UtcNow });
        await _db.SaveChangesAsync();

        await _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest(
        [
            new MaterialSortOrderRuleDto("TH", "Thép", 1, IsActive: true),
        ]));

        var scanned = await _sortService.ScanPrefixesAsync();

        // Unconfigured come first ordered by count DESC then Prefix ASC, then configured
        Assert.Equal(["PK", "BONG", "TH"], scanned.Select(x => x.Prefix).ToList());

        var pk = scanned[0];
        Assert.Equal(2, pk.MaterialCount);
        Assert.False(pk.AlreadyConfigured);
        Assert.Equal("Phụ kiện đường ống", pk.SuggestedLabel);
        Assert.Equal(["PK0005", "PK0212"], pk.SampleCodes);

        var bong = scanned[1];
        Assert.Equal(1, bong.MaterialCount);
        Assert.False(bong.AlreadyConfigured);
        Assert.Equal("Vật tư chính", bong.SuggestedLabel); // Level 1 fallback
        Assert.Equal(["BONG030"], bong.SampleCodes);

        var th = scanned[2];
        Assert.Equal(4, th.MaterialCount);
        Assert.True(th.AlreadyConfigured);
        Assert.Equal("Thép hình & tấm", th.SuggestedLabel);
        Assert.Equal(3, th.SampleCodes.Count);
        Assert.Equal(["TH-H200", "TH-TAM-2", "TH-TAM-10"], th.SampleCodes);
    }

    [Fact]
    public async Task MaterialSortOrderController_EnforcesRoutesPermissionsAndBadRequest()
    {
        var type = typeof(MaterialSortOrderController);
        Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Equal("api/warehouse/settings/material-sort-order", type.GetCustomAttribute<RouteAttribute>()?.Template);

        var getMethod = type.GetMethod(nameof(MaterialSortOrderController.Get));
        Assert.NotNull(getMethod?.GetCustomAttribute<AuthorizeAttribute>());

        var putMethod = type.GetMethod(nameof(MaterialSortOrderController.Update));
        var putPerm = putMethod?.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(putPerm);
        Assert.Equal(
            PermissionPolicies.AnyName("wms.categories.update", "wms.materials.update"),
            putPerm.Policy);

        var scanMethod = type.GetMethod(nameof(MaterialSortOrderController.ScanPrefixes));
        var scanPerm = scanMethod?.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(scanPerm);
        Assert.Equal(
            PermissionPolicies.AnyName(
                "wms.categories.view:all",
                "wms.categories.update",
                "wms.materials.view:all",
                "wms.materials.update"),
            scanPerm.Policy);

        var controller = new MaterialSortOrderController(_sortService);
        var bad = await controller.Update(
            new UpdateMaterialSortOrderRequest([new MaterialSortOrderRuleDto("", "L", 1)]),
            default);
        Assert.IsType<BadRequestObjectResult>(bad.Result);
    }

    // ── Step 3: Live End-to-End Reordering Across Modules ──────────────────

    private async Task SeedSortingScenarioAsync()
    {
        _db.MaterialCategories.AddRange(
            new MaterialCategory { Id = 1, Code = "C1", Name = "Vật tư", Level = 1, IsActive = true },
            new MaterialCategory { Id = 2, Code = "C2", Name = "Thép & Phụ kiện", Level = 2, ParentId = 1, IsActive = true });

        _db.MaterialUnits.Add(new MaterialUnit { Id = 1, Name = "Cái", IsActive = true });

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-SORT-01",
            ProjectName = "Dự án Sắp Xếp",
            ProjectType = ProjectType.Project,
            PmName = "PM Test",
            Status = ProjectStatus.Active,
        });

        _db.WmsWarehouses.AddRange(
            new WmsWarehouse { Id = WmsWarehouseIds.General, Code = WmsWarehouseIds.General, Name = "Kho tồn", Group = "Kho công ty", Status = "active" },
            new WmsWarehouse { Id = WmsWarehouseIds.Factory, Code = WmsWarehouseIds.Factory, Name = "Kho vật tư phụ", Group = "Kho công ty", Status = "active" });

        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-01",
            SupplierName = "NCC Test",
            ApprovalStatus = SupplierApprovalStatuses.Approved,
            MaxDebtDays = 30,
        });

        // Alphabetical order would be: BAO-CACH, BAO-ONG-2, BAO-ONG-10, PK0212, TH-2, TH-10
        // Configured order: TH (1), BAO-ONG (2), BAO (3), PK (4)
        _db.Materials.AddRange(
            new Material { MaterialCode = "PK0212", MaterialName = "Phụ kiện PK0212", CategoryId = 2, Unit = "Cái", IsActive = true },
            new Material { MaterialCode = "BAO-CACH", MaterialName = "Bảo ôn cách nhiệt", CategoryId = 2, Unit = "Cái", IsActive = true },
            new Material { MaterialCode = "BAO-ONG-10", MaterialName = "Bảo ôn ống 10", CategoryId = 2, Unit = "Cái", IsActive = true },
            new Material { MaterialCode = "BAO-ONG-2", MaterialName = "Bảo ôn ống 2", CategoryId = 2, Unit = "Cái", IsActive = true },
            new Material { MaterialCode = "TH-10", MaterialName = "Thép 10", CategoryId = 2, Unit = "Cái", IsActive = true },
            new Material { MaterialCode = "TH-2", MaterialName = "Thép 2", CategoryId = 2, Unit = "Cái", IsActive = true });

        await _db.SaveChangesAsync();

        await _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest(
        [
            new MaterialSortOrderRuleDto("TH", "Thép", 1, true),
            new MaterialSortOrderRuleDto("BAO-ONG", "Bảo ôn ống", 2, true),
            new MaterialSortOrderRuleDto("BAO", "Bảo ôn", 3, true),
            new MaterialSortOrderRuleDto("PK", "Phụ kiện", 4, true),
        ]));
    }

    private static readonly string[] ExpectedOrder =
        ["TH-2", "TH-10", "BAO-ONG-2", "BAO-ONG-10", "BAO-CACH", "PK0212"];

    [Fact]
    public async Task MaterialsController_GetAllPagedAllAndExportExcel_ApplyGlobalSortOrder()
    {
        await SeedSortingScenarioAsync();

        var controller = new MaterialsController(
            _db,
            new MaterialImportExcelService(_db),
            _user,
            new MaterialCodeRenameService(_db),
            _sortService);

        // all = true
        var allAction = await controller.GetAll(all: true, ct: CancellationToken.None);
        var allOk = Assert.IsType<OkObjectResult>(allAction.Result);
        var allPaged = Assert.IsType<PagedResult<MaterialDto>>(allOk.Value);
        Assert.Equal(ExpectedOrder, allPaged.Items.Select(x => x.MaterialCode).ToList());

        // Paged Skip/Take across pages
        var page1Action = await controller.GetAll(page: 1, pageSize: 2, ct: CancellationToken.None);
        var page1 = Assert.IsType<PagedResult<MaterialDto>>(Assert.IsType<OkObjectResult>(page1Action.Result).Value);
        Assert.Equal(["TH-2", "TH-10"], page1.Items.Select(x => x.MaterialCode).ToList());

        var page2Action = await controller.GetAll(page: 2, pageSize: 2, ct: CancellationToken.None);
        var page2 = Assert.IsType<PagedResult<MaterialDto>>(Assert.IsType<OkObjectResult>(page2Action.Result).Value);
        Assert.Equal(["BAO-ONG-2", "BAO-ONG-10"], page2.Items.Select(x => x.MaterialCode).ToList());

        // ExportExcel
        var exportResult = await controller.ExportExcel(ct: CancellationToken.None);
        var fileResult = Assert.IsType<FileContentResult>(exportResult);
        using var ms = new MemoryStream(fileResult.FileContents);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheet(1);
        var exportedCodes = Enumerable.Range(2, 6).Select(r => ws.Cell(r, 2).GetString()).ToList();
        Assert.Equal(ExpectedOrder, exportedCodes);
    }

    [Fact]
    public async Task StockAndProjectInventory_ApplyGlobalSortOrder()
    {
        await SeedSortingScenarioAsync();
        var inventory = new InventoryDomainService(_db);

        foreach (var code in new[] { "PK0212", "BAO-CACH", "BAO-ONG-10", "BAO-ONG-2", "TH-10", "TH-2" })
        {
            _db.WarehouseInventories.Add(new WarehouseInventory
            {
                WarehouseId = WmsWarehouseIds.General,
                MaterialCode = code,
                Qty = 10m,
            });
            _db.ProjectInventories.Add(new ProjectInventory
            {
                ProjectCode = "DA-SORT-01",
                MaterialCode = code,
                ActualImportQty = 5m,
                ActualExportQty = 1m,
            });
        }
        await _db.SaveChangesAsync();

        var stockController = new StockController(_db, inventory, _user, materialSortOrder: _sortService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission)], "Test")),
                },
            },
        };

        var matrixRes = await stockController.Matrix(CancellationToken.None);
        var matrix = Assert.IsType<List<StockMatrixRowDto>>(Assert.IsType<OkObjectResult>(matrixRes.Result).Value);
        Assert.Equal(ExpectedOrder, matrix.Select(x => x.MaterialCode).ToList());

        var whRes = await stockController.GetWarehouseStock(WmsWarehouseIds.General, CancellationToken.None);
        var whRows = Assert.IsType<List<WarehouseStockItemDto>>(Assert.IsType<OkObjectResult>(whRes.Result).Value);
        Assert.Equal(ExpectedOrder, whRows.Select(x => x.MaterialCode).ToList());

        var availRes = await stockController.CompanyAvailability(CancellationToken.None);
        var availRows = Assert.IsType<List<CompanyStockAvailabilityDto>>(Assert.IsType<OkObjectResult>(availRes.Result).Value);
        Assert.Equal(ExpectedOrder, availRows.Select(x => x.MaterialCode).ToList());

        var projectsController = new ProjectsController(
            _db,
            inventory,
            new FakeProjectBudgetService(),
            new InlineValidator<CreateProjectRequest>(),
            new InlineValidator<UpdateProjectRequest>(),
            _user,
            _sortService);

        var projInvRes = await projectsController.GetInventory("DA-SORT-01", CancellationToken.None);
        var projInv = Assert.IsType<List<ProjectInventoryDto>>(Assert.IsType<OkObjectResult>(projInvRes.Result).Value);
        Assert.Equal(ExpectedOrder, projInv.Select(x => x.MaterialCode).ToList());
    }

    [Fact]
    public async Task PurchasePlanAndPurchaseOrder_ReorderLinesWithDtoLineNo1ToNWithoutMutatingDb()
    {
        await SeedSortingScenarioAsync();

        var planService = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _user,
            new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            materialSortOrder: _sortService);

        var orderService = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            planService,
            _user,
            new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator(),
            materialSortOrder: _sortService);

        // Insert plan directly in reverse order + service/expense lines
        var plan = new PurchasePlan
        {
            Code = "KHMH-SORT-01",
            ProjectCode = "DA-SORT-01",
            Status = PurchasePlanStatuses.Approved,
            Kind = PurchasePlanKinds.Plan,
            TargetScope = PurchaseTargetScopes.Project,
            Lines =
            [
                new PurchasePlanLine { PlanCode = "KHMH-SORT-01", LineNo = 1, LineType = "material", MaterialCode = "PK0212", ProductName = "PK", Unit = "Cái", Quantity = 10, SelectedSupplierName = "NCC Test", SelectedUnitPrice = 1000 },
                new PurchasePlanLine { PlanCode = "KHMH-SORT-01", LineNo = 2, LineType = "service", MaterialCode = "DV-02", ProductName = "Vận chuyển", Unit = "Chuyến", Quantity = 1, SelectedSupplierName = "NCC Test", SelectedUnitPrice = 500 },
                new PurchasePlanLine { PlanCode = "KHMH-SORT-01", LineNo = 3, LineType = "material", MaterialCode = "BAO-CACH", ProductName = "BAO", Unit = "Cái", Quantity = 10, SelectedSupplierName = "NCC Test", SelectedUnitPrice = 1000 },
                new PurchasePlanLine { PlanCode = "KHMH-SORT-01", LineNo = 4, LineType = "material", MaterialCode = "BAO-ONG-2", ProductName = "BAO-ONG", Unit = "Cái", Quantity = 10, SelectedSupplierName = "NCC Test", SelectedUnitPrice = 1000 },
                new PurchasePlanLine { PlanCode = "KHMH-SORT-01", LineNo = 5, LineType = "expense", MaterialCode = "CP-01", ProductName = "Chi phí bốc xếp", Unit = "Lần", Quantity = 1, SelectedSupplierName = "NCC Test", SelectedUnitPrice = 300 },
                new PurchasePlanLine { PlanCode = "KHMH-SORT-01", LineNo = 6, LineType = "material", MaterialCode = "TH-2", ProductName = "TH", Unit = "Cái", Quantity = 10, SelectedSupplierName = "NCC Test", SelectedUnitPrice = 1000 },
            ],
        };
        _db.PurchasePlans.Add(plan);
        await _db.SaveChangesAsync();

        var planDto = await planService.GetByCodeAsync("KHMH-SORT-01");
        Assert.NotNull(planDto);

        // Materials sorted by prefix rank, then service & expense preserved in relative order at bottom
        Assert.Equal(
            ["TH-2", "BAO-ONG-2", "BAO-CACH", "PK0212", "DV-02", "CP-01"],
            planDto.Lines.Select(l => l.MaterialCode).ToList());
        Assert.Equal([1, 2, 3, 4, 5, 6], planDto.Lines.Select(l => l.LineNo).ToList());

        // DB tracked LineNo must NOT be mutated
        var dbLines = await _db.PurchasePlanLines.AsNoTracking()
            .Where(l => l.PlanCode == "KHMH-SORT-01")
            .OrderBy(l => l.LineNo)
            .ToListAsync();
        Assert.Equal(["PK0212", "DV-02", "BAO-CACH", "BAO-ONG-2", "CP-01", "TH-2"],
            dbLines.Select(l => l.MaterialCode).ToList());

        // Purchase Order detail lines also sorted
        var po = new PurchaseOrder
        {
            Code = "PO-SORT-01",
            PlanCode = "KHMH-SORT-01",
            ProjectCode = "DA-SORT-01",
            SupplierId = 1,
            SupplierNameSnapshot = "NCC Test",
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            Items = plan.Lines.Select(l => new PurchaseOrderItem
            {
                PoCode = "PO-SORT-01",
                PlanLineId = l.Id,
                PlanLine = l,
                MaterialCode = l.MaterialCode,
                Sku = l.MaterialCode ?? "",
                Name = l.ProductName,
                Unit = l.Unit,
                Ordered = l.Quantity,
                PoPrice = 1000,
            }).ToList(),
        };
        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync();

        var poDto = await orderService.GetByCodeAsync("PO-SORT-01");
        Assert.NotNull(poDto);
        Assert.Equal(
            ["TH-2", "BAO-ONG-2", "BAO-CACH", "PK0212", "DV-02", "CP-01"],
            poDto.Lines.Select(i => i.MaterialCode).ToList());

        // When no active rules exist, preserve DB LineNo order
        await _sortService.UpdateSettingsAsync(new UpdateMaterialSortOrderRequest([]));
        var planNoRules = await planService.GetByCodeAsync("KHMH-SORT-01");
        Assert.NotNull(planNoRules);
        Assert.Equal(["PK0212", "DV-02", "BAO-CACH", "BAO-ONG-2", "CP-01", "TH-2"],
            planNoRules.Lines.Select(l => l.MaterialCode).ToList());
    }

    [Fact]
    public async Task WmsVouchersAndReports_ApplyGlobalSortOrder()
    {
        await SeedSortingScenarioAsync();
        var inventory = new InventoryDomainService(_db);
        var freezeGuard = new StocktakeFreezeGuard(_db);
        var activity = new FakeActivityEventWriter();
        var storage = new FakeFileStorage();
        var budget = new FakeProjectBudgetService();

        var importService = new ImportApplicationService(
            _db,
            inventory,
            budget,
            freezeGuard,
            _user,
            new PurchaseOrderReceiptService(_db, new FakePurchaseWarrantyService(), _sortService),
            new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(),
            storage,
            activity,
            _sortService);

        var exportService = new ExportApplicationService(
            _db,
            inventory,
            freezeGuard,
            _user,
            new FakeWmsCatalogQueryService(),
            importService,
            activity,
            _sortService);

        var transferService = new TransferApplicationService(
            _db,
            inventory,
            freezeGuard,
            _user,
            activity,
            _sortService);

        var reportService = new WmsReportService(_db, _sortService);

        var reversedCodes = new[] { "PK0212", "BAO-CACH", "BAO-ONG-10", "BAO-ONG-2", "TH-10", "TH-2" };

        var nk = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-SORT-01",
            TransactionType = TransactionType.Import,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 6, 10, 9, 0, 0, DateTimeKind.Utc),
            ProjectCode = "DA-SORT-01",
            BeneficiaryProjectCode = "DA-SORT-01",
            WarehouseId = WmsWarehouseIds.General,
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new WarehouseTransactionItem
            {
                TicketCode = "NK-SORT-01",
                MaterialCode = c,
                MaterialNameSnapshot = c,
                UnitSnapshot = "Cái",
                Quantity = 10m,
                UnitPrice = 1000m,
            }).ToList(),
        };

        var xk = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "XK-SORT-01",
            TransactionType = TransactionType.Export,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 6, 11, 10, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 6, 11, 9, 0, 0, DateTimeKind.Utc),
            ProjectCode = "DA-SORT-01",
            BeneficiaryProjectCode = "DA-SORT-01",
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new WarehouseTransactionItem
            {
                TicketCode = "XK-SORT-01",
                MaterialCode = c,
                MaterialNameSnapshot = c,
                UnitSnapshot = "Cái",
                Quantity = 2m,
                UnitPrice = 1000m,
            }).ToList(),
        };

        var kc = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "KC-SORT-01",
            TransactionType = TransactionType.Transfer,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 6, 12, 10, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 6, 12, 9, 0, 0, DateTimeKind.Utc),
            FromWarehouseId = WmsWarehouseIds.General,
            ToWarehouseId = "DA-SORT-01",
            BeneficiaryProjectCode = "DA-SORT-01",
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new WarehouseTransactionItem
            {
                TicketCode = "KC-SORT-01",
                MaterialCode = c,
                MaterialNameSnapshot = c,
                UnitSnapshot = "Cái",
                Quantity = 3m,
                UnitPrice = 1000m,
            }).ToList(),
        };

        // Pure company warehouse import for AccountingSummary
        var nkWh = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-SORT-WH",
            TransactionType = TransactionType.Import,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 6, 9, 10, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 6, 9, 9, 0, 0, DateTimeKind.Utc),
            WarehouseId = WmsWarehouseIds.General,
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new WarehouseTransactionItem
            {
                TicketCode = "NK-SORT-WH",
                MaterialCode = c,
                MaterialNameSnapshot = c,
                UnitSnapshot = "Cái",
                Quantity = 20m,
                UnitPrice = 1000m,
            }).ToList(),
        };

        foreach (var c in reversedCodes)
        {
            _db.ProjectInventories.Add(new ProjectInventory
            {
                ProjectCode = "DA-SORT-01",
                MaterialCode = c,
                ActualImportQty = 13m,
                ActualExportQty = 2m,
            });
        }

        _db.WarehouseTransactions.AddRange(nkWh, nk, xk, kc);
        await _db.SaveChangesAsync();

        var importList = await importService.ListAsync();
        Assert.Equal(ExpectedOrder, importList.First(x => x.VoucherCode == "NK-SORT-01").Items.Select(i => i.Sku).ToList());
        var importDetail = await importService.GetByIdAsync("NK-SORT-01");
        Assert.NotNull(importDetail);
        Assert.Equal(ExpectedOrder, importDetail.Items.Select(i => i.Sku).ToList());

        var exportList = await exportService.ListAsync();
        Assert.Equal(ExpectedOrder, exportList.First(x => x.VoucherCode == "XK-SORT-01").Items.Select(i => i.Sku).ToList());
        var exportDetail = await exportService.GetByIdAsync("XK-SORT-01");
        Assert.NotNull(exportDetail);
        Assert.Equal(ExpectedOrder, exportDetail.Items.Select(i => i.Sku).ToList());

        var transferList = await transferService.ListAsync();
        Assert.Equal(ExpectedOrder, transferList.First(x => x.VoucherCode == "KC-SORT-01").Items.Select(i => i.Sku).ToList());
        var transferDetail = await transferService.GetByIdAsync("KC-SORT-01");
        Assert.NotNull(transferDetail);
        Assert.Equal(ExpectedOrder, transferDetail.Items.Select(i => i.Sku).ToList());

        // Reports
        var stockReport = await reportService.GetStockReportAsync("DA-SORT-01");
        Assert.Equal(ExpectedOrder, stockReport.Select(r => r.MaterialCode).ToList());

        var from = new DateOnly(2026, 6, 1);
        var to = new DateOnly(2026, 6, 30);

        var acctSummary = await reportService.GetAccountingSummaryAsync(from, to);
        Assert.Equal(ExpectedOrder, acctSummary.Rows.Select(r => r.MaterialCode).ToList());

        var projSummary = await reportService.GetProjectXntSummaryAsync(from, to, "DA-SORT-01", null);
        Assert.Equal(ExpectedOrder, projSummary.Select(r => r.MaterialCode).ToList());

        var projDetail = await reportService.GetProjectXntDetailAsync(from, to, "DA-SORT-01", null);
        var nkDetailCodes = projDetail.Where(r => r.TicketCode == "NK-SORT-01").Select(r => r.MaterialCode).ToList();
        Assert.Equal(ExpectedOrder, nkDetailCodes);

        var companyTotal = await reportService.GetCompanyTotalAsync(from, to);
        Assert.Equal(ExpectedOrder, companyTotal.Select(r => r.MaterialCode).ToList());
    }

    [Fact]
    public async Task RemainingModules_RevisionsReceiptsEstimatesPriceBooksDashboardArrivalPlansDefectsStocktakesConversion_ApplyGlobalSortOrder()
    {
        await SeedSortingScenarioAsync();

        var idOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"material-sort-id-{Guid.NewGuid():N}")
            .Options;
        using var identityDb = new IdentityDbContext(idOptions);

        var inventory = new InventoryDomainService(_db);
        var freezeGuard = new StocktakeFreezeGuard(_db);
        var activity = new FakeActivityEventWriter();
        var storage = new FakeFileStorage();
        var sortPlan = await _sortService.GetSortPlanAsync();

        // 1. PurchasePlan + Revisions, PurchaseOrder + Revisions, PurchaseOrderReceiptService
        var planService = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), _user, activity,
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator(),
            inventory, _sortService);
        var orderService = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), planService, _user, activity, storage,
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator(),
            inventory, materialSortOrder: _sortService);
        var receiptService = new PurchaseOrderReceiptService(_db, new FakePurchaseWarrantyService(), _sortService);

        var reversedCodes = new[] { "PK0212", "BAO-CACH", "BAO-ONG-10", "BAO-ONG-2", "TH-10", "TH-2" };
        var plan = new PurchasePlan
        {
            Code = "KHMH-REV-01",
            ProjectCode = "DA-SORT-01",
            Status = PurchasePlanStatuses.Approved,
            Kind = PurchasePlanKinds.Plan,
            TargetScope = PurchaseTargetScopes.Project,
            Lines = reversedCodes.Select((c, idx) => new PurchasePlanLine
            {
                PlanCode = "KHMH-REV-01",
                LineNo = idx + 1,
                LineType = PurchasePlanLineTypes.Material,
                MaterialCode = c,
                ProductName = c,
                Unit = "Cái",
                Quantity = 10m,
                SelectedSupplierName = "NCC Test",
                SelectedUnitPrice = 1000m,
                ExpectedDeliveryDate = new DateOnly(2026, 7, 1),
            }).ToList(),
        };
        _db.PurchasePlans.Add(plan);
        await _db.SaveChangesAsync();

        var planRev = await planService.CreateRevisionAsync("KHMH-REV-01", new CreatePurchasePlanRevisionRequest("Test"));
        Assert.NotNull(planRev);
        Assert.Equal(ExpectedOrder, planRev.Lines.Select(l => l.MaterialCode).ToList());
        Assert.Equal([1, 2, 3, 4, 5, 6], planRev.Lines.Select(l => l.LineNo).ToList());

        var po = new PurchaseOrder
        {
            Code = "PO-REV-01",
            PlanCode = "KHMH-REV-01",
            ProjectCode = "DA-SORT-01",
            SupplierId = 1,
            SupplierNameSnapshot = "NCC Test",
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
            Items = plan.Lines.Select(l => new PurchaseOrderItem
            {
                PoCode = "PO-REV-01",
                PlanLineId = l.Id,
                PlanLine = l,
                MaterialCode = l.MaterialCode,
                Sku = l.MaterialCode!,
                Name = l.ProductName,
                Unit = l.Unit,
                Ordered = l.Quantity,
                PoPrice = 1000m,
                ExpectedDeliveryDate = new DateOnly(2026, 7, 1),
            }).ToList(),
        };
        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync();

        var poRev = await orderService.CreateRevisionAsync("PO-REV-01", new CreatePurchaseOrderRevisionRequest("Test"));
        Assert.NotNull(poRev);
        Assert.Equal(ExpectedOrder, poRev.Lines.Select(l => l.MaterialCode).ToList());

        var poPreview = await receiptService.PreviewImportFromPoAsync("PO-REV-01");
        Assert.Equal(ExpectedOrder, poPreview.Lines.Select(l => l.MaterialCode).ToList());

        var poDraft = await receiptService.BuildImportDraftFromPoAsync("PO-REV-01");
        Assert.Equal(ExpectedOrder, poDraft.Items.Select(i => i.Sku).ToList());

        // 2. ArrivalPlansController
        var arrivalController = new ArrivalPlansController(
            _db, _user, new ProjectWarehouseAccessService(_db, _user), _sortService);
        var arrivalRes = await arrivalController.List();
        var arrivalDto = Assert.IsType<ArrivalPlanListResponse>(Assert.IsType<OkObjectResult>(arrivalRes.Result).Value);
        var arrivalProj = Assert.Single(arrivalDto.Projects);
        Assert.Equal(ExpectedOrder, arrivalProj.Lines.Select(l => l.MaterialCode).ToList());

        // 3. PurchaseEstimateService
        var estimate = new PurchaseEstimate
        {
            Id = Guid.NewGuid(),
            Code = "DT-0001",
            ProjectCode = "DA-SORT-01",
            Title = "Dự toán Sort",
            Status = PurchaseEstimateStatuses.Draft,
            CurrentVersion = 1,
            Versions =
            [
                new PurchaseEstimateVersion
                {
                    Id = Guid.NewGuid(),
                    VersionNumber = 1,
                    Lines = reversedCodes.Select(c => new PurchaseEstimateLine
                    {
                        MaterialCode = c,
                        MaterialName = c,
                        CategoryName = "Thép & Phụ kiện",
                        Unit = "Cái",
                        NewQty = 5m,
                        EstimateUnitPrice = 1000m,
                    }).ToList(),
                },
            ],
        };
        _db.PurchaseEstimates.Add(estimate);
        await _db.SaveChangesAsync();

        var estimateService = new PurchaseEstimateService(
            _db, identityDb, _user, new PurchasePlanCodeGenerator(_db), planService, activity, _sortService);
        var estDetail = await estimateService.GetByIdAsync(estimate.Id, 1);
        Assert.NotNull(estDetail);
        Assert.Equal(ExpectedOrder, estDetail.Lines.Select(l => l.MaterialCode).ToList());

        // 4. PurchasePriceBookService & SupplierPriceBookService
        var priceBook = new PurchasePriceBookService(_db, _user, _sortService);
        var pbItems = await priceBook.ListItemsAsync(null, null, null, null);
        Assert.Equal(ExpectedOrder, pbItems.Select(x => x.MaterialCode).ToList());
        var pbMatrix = await priceBook.MatrixAsync(1);
        Assert.Equal(ExpectedOrder, pbMatrix.Rows.Select(x => x.MaterialCode).ToList());

        foreach (var c in reversedCodes)
        {
            _db.SupplierPriceEntries.Add(new SupplierPriceEntry
            {
                MaterialCode = c,
                MaterialName = c,
                SupplierId = 1,
                SupplierName = "NCC Test",
                Unit = "Cái",
                UnitPrice = 1000m,
                ValidFrom = new DateOnly(2026, 6, 1),
                Status = SupplierPriceStatuses.Active,
                CreatedById = _user.Id,
                CreatedByName = _user.Name,
            });
        }
        await _db.SaveChangesAsync();

        var supplierPriceBook = new SupplierPriceBookService(_db, _user, _sortService);
        var spList = await supplierPriceBook.ListAsync(null, null, null, null, false);
        Assert.Equal(ExpectedOrder, spList.Items.Select(x => x.MaterialCode).ToList());

        // 5. PurchasingDashboardService (FactoryStock + FactoryProjectPlanLines + FactoryProjectExports)
        foreach (var c in reversedCodes)
        {
            _db.WarehouseInventories.Add(new WarehouseInventory
            {
                WarehouseId = WmsWarehouseIds.Factory,
                MaterialCode = c,
                Qty = 10m,
            });
        }
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "KC-FAC-01",
            TransactionType = TransactionType.Transfer,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Utc),
            FromWarehouseId = WmsWarehouseIds.Factory,
            ToWarehouseId = "DA-SORT-01",
            BeneficiaryProjectCode = "DA-SORT-01",
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new WarehouseTransactionItem
            {
                TicketCode = "KC-FAC-01",
                MaterialCode = c,
                MaterialNameSnapshot = c,
                UnitSnapshot = "Cái",
                Quantity = 2m,
                UnitPrice = 1000m,
            }).ToList(),
        });
        await _db.SaveChangesAsync();

        var dashboard = new PurchasingDashboardService(_db, identityDb, inventory, _sortService);
        var facStock = await dashboard.GetFactoryStockAsync(true);
        Assert.Equal(ExpectedOrder, facStock.Select(x => x.MaterialCode).ToList());
        var facPlanLines = await dashboard.GetFactoryProjectPlanLinesAsync("DA-SORT-01", true);
        Assert.Equal(ExpectedOrder, facPlanLines.Select(x => x.MaterialCode).ToList());
        var facExports = await dashboard.GetFactoryProjectExportsAsync("DA-SORT-01", null, null, null, null, true);
        Assert.Equal(ExpectedOrder, facExports.Rows.Select(x => x.MaterialCode).ToList());

        // 6. ExportReturnApplicationService, PurchaseDefectApplicationService, StocktakesController, WmsMapper.ToConversion
        var xkSource = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "XK-SRC-01",
            TransactionType = TransactionType.Export,
            ApprovalStatus = ApprovalStatus.Approved,
            ProjectCode = "DA-SORT-01",
            BeneficiaryProjectCode = "DA-SORT-01",
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new WarehouseTransactionItem
            {
                TicketCode = "XK-SRC-01",
                MaterialCode = c,
                MaterialNameSnapshot = c,
                UnitSnapshot = "Cái",
                Quantity = 5m,
            }).ToList(),
        };
        var ht = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "HT-SORT-01",
            TransactionType = TransactionType.ExportReturn,
            ApprovalStatus = ApprovalStatus.Pending,
            ProjectCode = "DA-SORT-01",
            BeneficiaryProjectCode = "DA-SORT-01",
            LinkedTicketCode = "XK-SRC-01",
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new WarehouseTransactionItem
            {
                TicketCode = "HT-SORT-01",
                MaterialCode = c,
                MaterialNameSnapshot = c,
                UnitSnapshot = "Cái",
                Quantity = 1m,
            }).ToList(),
        };
        _db.WarehouseTransactions.AddRange(xkSource, ht);

        var defectService = new PurchaseDefectApplicationService(
            _db, _user, storage, inventory, activity, _sortService);
        var hlPreview = await defectService.PreviewFromPoAsync("PO-REV-01");
        Assert.Equal(ExpectedOrder, hlPreview.Lines.Select(l => l.MaterialCode).ToList());

        var stocktake = new Stocktake
        {
            Id = "st-sort-01",
            VoucherCode = "KK-SORT-01",
            VoucherDate = new DateOnly(2026, 6, 20),
            WarehouseId = WmsWarehouseIds.General,
            WarehouseName = "Kho tồn",
            Status = "pending",
            CreatedByName = "Tester",
            Items = reversedCodes.Select(c => new StocktakeItem
            {
                StocktakeId = "st-sort-01",
                MaterialCode = c,
                Sku = c,
                Name = c,
                SystemQty = 10m,
                ActualQty = 10m,
            }).ToList(),
        };
        _db.Stocktakes.Add(stocktake);
        await _db.SaveChangesAsync();

        var exportReturnService = new ExportReturnApplicationService(
            _db, inventory, freezeGuard, _user, storage, activity, _sortService);
        var htDetail = await exportReturnService.GetByIdAsync("HT-SORT-01");
        Assert.NotNull(htDetail);
        Assert.Equal(ExpectedOrder, htDetail.Items.Select(i => i.Sku).ToList());

        var stocktakeController = new StocktakesController(
            _db, _user, new ProjectWarehouseAccessService(_db, _user),
            new StocktakeApplicationService(_db, inventory, _sortService),
            inventory, activity, _sortService);
        var stDetailRes = await stocktakeController.GetById("st-sort-01", CancellationToken.None);
        var stDetail = Assert.IsType<StocktakeDto>(Assert.IsType<OkObjectResult>(stDetailRes.Result).Value);
        Assert.Equal(ExpectedOrder, stDetail.Items.Select(i => i.Sku).ToList());

        var conversion = new Conversion
        {
            Id = "conv-1",
            VoucherCode = "CD-01",
            VoucherDate = new DateOnly(2026, 6, 20),
            Items = reversedCodes.Select(c => new ConversionItem
            {
                ConversionId = "conv-1",
                MaterialCode = c,
                Sku = c,
                Name = c,
                Qty = 1m,
                Unit = "Cái",
            }).ToList(),
        };
        var convDto = WmsMapper.ToConversion(conversion, sortPlan);
        Assert.Equal(ExpectedOrder, convDto.Items.Select(i => i.Sku).ToList());
    }
}
