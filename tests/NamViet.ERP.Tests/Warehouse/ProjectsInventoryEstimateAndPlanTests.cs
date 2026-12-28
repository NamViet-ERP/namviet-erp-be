using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Warehouse;

public sealed class ProjectsInventoryEstimateAndPlanTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ProjectsController _controller;

    public ProjectsInventoryEstimateAndPlanTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"proj-inv-est-plan-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);

        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = ["wms.projects.view:all", "wms.warehouse_projects.view"],
        };

        _controller = new ProjectsController(
            _db,
            new InventoryDomainService(_db),
            new FakeProjectBudgetService(),
            new InlineValidator<CreateProjectRequest>(),
            new InlineValidator<UpdateProjectRequest>(),
            admin);

        SeedCategory();
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private void SeedCategory()
    {
        _db.MaterialCategories.Add(new MaterialCategory
        {
            Id = 1,
            Code = "VT",
            Name = "Vật tư",
            Level = 2,
            IsActive = true,
        });
        _db.SaveChanges();
    }

    private void SeedProjectAndMaterial(string projectCode, string materialCode, string materialName, string unit)
    {
        if (!_db.Projects.Any(p => p.ProjectCode == projectCode))
        {
            _db.Projects.Add(new Project
            {
                ProjectCode = projectCode,
                ProjectName = $"Dự án {projectCode}",
                ProjectType = ProjectType.Project,
                Status = ProjectStatus.Active,
            });
        }

        if (!_db.Materials.Any(m => m.MaterialCode == materialCode))
        {
            _db.Materials.Add(new Material
            {
                MaterialCode = materialCode,
                MaterialName = materialName,
                CategoryId = 1,
                Unit = unit,
                IsActive = true,
            });
        }

        _db.SaveChanges();
    }

    private void AddEstimate(
        string code,
        string projectCode,
        string status,
        int currentVersion,
        DateTime? deletedAt,
        params (int VersionNumber, string MaterialCode, string MaterialName, string Unit, decimal NewQty)[] lines)
    {
        var estimate = new PurchaseEstimate
        {
            Id = Guid.NewGuid(),
            Code = code,
            ProjectCode = projectCode,
            Title = $"Dự toán {code}",
            Status = status,
            CurrentVersion = currentVersion,
            CreatedById = Guid.Empty,
            CreatedByName = "Kỹ thuật",
            UpdatedById = Guid.Empty,
            UpdatedByName = "Kỹ thuật",
            DeletedAt = deletedAt,
        };
        _db.PurchaseEstimates.Add(estimate);

        foreach (var group in lines.GroupBy(l => l.VersionNumber))
        {
            var version = new PurchaseEstimateVersion
            {
                Id = Guid.NewGuid(),
                EstimateId = estimate.Id,
                VersionNumber = group.Key,
                UpdatedById = Guid.Empty,
                UpdatedByName = "Kỹ thuật",
                DeletedAt = deletedAt,
            };
            _db.PurchaseEstimateVersions.Add(version);

            foreach (var line in group)
            {
                _db.PurchaseEstimateLines.Add(new PurchaseEstimateLine
                {
                    Id = Guid.NewGuid(),
                    VersionId = version.Id,
                    MaterialCode = line.MaterialCode,
                    MaterialName = line.MaterialName,
                    Unit = line.Unit,
                    OldQty = 0m,
                    NewQty = line.NewQty,
                    EstimateUnitPrice = 100_000m,
                    DeletedAt = deletedAt,
                });
            }
        }

        _db.SaveChanges();
    }

    private void AddPlan(
        string code,
        string projectCode,
        string status,
        string kind,
        string targetScope,
        bool isLatestRevision,
        DateTime? deletedAt,
        params (string? LineType, string? MaterialCode, string ProductName, string Unit, decimal Quantity)[] lines)
    {
        var plan = new PurchasePlan
        {
            Code = code,
            ProjectCode = projectCode,
            Kind = kind,
            TargetScope = targetScope,
            Status = status,
            IsLatestRevision = isLatestRevision,
            DeletedAt = deletedAt,
        };
        _db.PurchasePlans.Add(plan);

        var lineNo = 1;
        foreach (var line in lines)
        {
            _db.PurchasePlanLines.Add(new PurchasePlanLine
            {
                PlanCode = code,
                LineNo = lineNo++,
                LineType = line.LineType!,
                MaterialCode = line.MaterialCode,
                ProductName = line.ProductName,
                Unit = line.Unit,
                Quantity = line.Quantity,
            });
        }

        _db.SaveChanges();
    }

    [Fact]
    public async Task GetInventory_aggregates_approved_estimate_current_version_only_and_excludes_draft_rejected_and_old_versions()
    {
        SeedProjectAndMaterial("DA-EST-01", "MAT-01", "Ống thép D114", "Cây");
        SeedProjectAndMaterial("DA-OTHER", "MAT-01", "Ống thép D114", "Cây");

        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-EST-01",
            MaterialCode = "MAT-01",
            ActualImportQty = 40m,
            ActualExportQty = 10m,
            MinStockQty = 5m,
        });
        _db.SaveChanges();

        // Approved estimate with CurrentVersion = 2 (v1 should be ignored, v2 summed; 0-qty and whitespace-code lines ignored)
        AddEstimate(
            "DT-0001", "DA-EST-01", PurchaseEstimateStatuses.Approved, currentVersion: 2, deletedAt: null,
            (1, "MAT-01", "Ống thép D114", "Cây", 999m),
            (2, "MAT-01", "Ống thép D114", "Cây", 100m),
            (2, "MAT-ZERO", "Vật tư SL 0", "Cây", 0m),
            (2, "   ", "Vật tư trống mã", "Cây", 50m));

        // Second approved estimate with case/whitespace differences in MaterialCode
        AddEstimate(
            "DT-0002", "DA-EST-01", PurchaseEstimateStatuses.Approved, currentVersion: 1, deletedAt: null,
            (1, "  mat-01 ", "Ống thép D114", "Cây", 25m));

        // Excluded estimates: Draft, PendingApproval, Rejected, Soft-deleted, and other project
        AddEstimate(
            "DT-0003", "DA-EST-01", PurchaseEstimateStatuses.Draft, currentVersion: 1, deletedAt: null,
            (1, "MAT-01", "Ống thép D114", "Cây", 500m));
        AddEstimate(
            "DT-0004", "DA-EST-01", PurchaseEstimateStatuses.PendingApproval, currentVersion: 1, deletedAt: null,
            (1, "MAT-01", "Ống thép D114", "Cây", 500m));
        AddEstimate(
            "DT-0005", "DA-EST-01", PurchaseEstimateStatuses.Rejected, currentVersion: 1, deletedAt: null,
            (1, "MAT-01", "Ống thép D114", "Cây", 500m));
        AddEstimate(
            "DT-0006", "DA-EST-01", PurchaseEstimateStatuses.Approved, currentVersion: 1, deletedAt: DateTime.UtcNow,
            (1, "MAT-01", "Ống thép D114", "Cây", 500m));
        AddEstimate(
            "DT-0007", "DA-OTHER", PurchaseEstimateStatuses.Approved, currentVersion: 1, deletedAt: null,
            (1, "MAT-01", "Ống thép D114", "Cây", 500m));

        var action = await _controller.GetInventory("DA-EST-01", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var items = Assert.IsType<List<ProjectInventoryDto>>(ok.Value);

        var row = Assert.Single(items);
        Assert.Equal("MAT-01", row.MaterialCode);
        Assert.Equal(5m, row.MinStockQty);
        Assert.Equal(30m, row.ActualInventoryQty);
        Assert.Equal(40m, row.ActualImportQty);
        Assert.Equal(125m, row.EstimatedQty);
        Assert.Equal(0m, row.PlannedPurchaseQty);
        Assert.Equal(85m, row.RemainingToImportQty);
    }

    [Fact]
    public async Task GetInventory_aggregates_valid_project_purchase_plans_and_excludes_draft_superseded_factory_and_non_material_lines()
    {
        SeedProjectAndMaterial("DA-PLAN-01", "MAT-01", "Cáp đồng CVV 3x10", "Mét");
        SeedProjectAndMaterial("DA-PLAN-01", "MAT-02", "Đầu cốt đồng M10", "Cái");

        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-PLAN-01",
            MaterialCode = "MAT-01",
            ActualImportQty = 10m,
        });
        _db.SaveChanges();

        // Included: Approved plan (material + non-material + legacy empty LineType + 0-qty/blank code ignored)
        AddPlan(
            "KH-0001", "DA-PLAN-01", PurchasePlanStatuses.Approved, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 50m),
            (PurchasePlanLineTypes.Service, "MAT-01", "Nhân công kéo cáp", "Gói", 200m),
            (PurchasePlanLineTypes.Expense, "MAT-01", "Chi phí vận chuyển", "Chuyến", 300m),
            ("", " mat-02 ", "Đầu cốt đồng M10", "Cái", 12m),
            (PurchasePlanLineTypes.Material, "MAT-ZERO", "Không SL", "Cái", 0m),
            (PurchasePlanLineTypes.Material, "   ", "Trống mã", "Cái", 25m));

        // Included: Approved adhoc
        AddPlan(
            "MS-0001", "DA-PLAN-01", PurchasePlanStatuses.Approved, PurchasePlanKinds.Adhoc, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "mat-01", "Cáp đồng CVV 3x10", "Mét", 15m));

        // Included: ActiveLegacy
        AddPlan(
            "KH-0002", "DA-PLAN-01", PurchasePlanStatuses.ActiveLegacy, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 5m));

        // Included: Closed
        AddPlan(
            "KH-0003", "DA-PLAN-01", PurchasePlanStatuses.Closed, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 10m));

        // Excluded: Draft, PendingL1, PendingL2, Rejected, Superseded, non-latest revision, Factory scope, Soft-deleted
        AddPlan(
            "KH-0004", "DA-PLAN-01", PurchasePlanStatuses.Draft, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));
        AddPlan(
            "KH-0005", "DA-PLAN-01", PurchasePlanStatuses.PendingL1, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));
        AddPlan(
            "KH-0006", "DA-PLAN-01", PurchasePlanStatuses.PendingL2, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));
        AddPlan(
            "KH-0007", "DA-PLAN-01", PurchasePlanStatuses.Rejected, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));
        AddPlan(
            "KH-0008", "DA-PLAN-01", PurchasePlanStatuses.Superseded, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: false, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));
        AddPlan(
            "KH-0009", "DA-PLAN-01", PurchasePlanStatuses.Approved, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: false, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));
        AddPlan(
            "NM-0001", "DA-PLAN-01", PurchasePlanStatuses.Approved, PurchasePlanKinds.Plan, PurchaseTargetScopes.Factory, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));
        AddPlan(
            "KH-0010", "DA-PLAN-01", PurchasePlanStatuses.Approved, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: DateTime.UtcNow,
            (PurchasePlanLineTypes.Material, "MAT-01", "Cáp đồng CVV 3x10", "Mét", 999m));

        var action = await _controller.GetInventory("DA-PLAN-01", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var items = Assert.IsType<List<ProjectInventoryDto>>(ok.Value);

        Assert.Equal(2, items.Count);

        var mat01 = Assert.Single(items, i => i.MaterialCode == "MAT-01");
        Assert.Equal(80m, mat01.PlannedPurchaseQty);

        var mat02 = Assert.Single(items, i => i.MaterialCode == "MAT-02");
        Assert.Equal("Đầu cốt đồng M10", mat02.MaterialName);
        Assert.Equal("Cái", mat02.Unit);
        Assert.Equal(0m, mat02.ActualImportQty);
        Assert.Equal(12m, mat02.PlannedPurchaseQty);
        Assert.Equal(0m, mat02.RemainingToImportQty);
    }

    [Fact]
    public async Task GetInventory_includes_unimported_materials_with_catalog_or_line_fallback_and_no_case_duplicates()
    {
        SeedProjectAndMaterial("DA-UNIMP-01", "MAT-CAT", "Cáp đồng CVV 4x16", "Mét");

        // MAT-CAT exists in db.Materials with uppercase code; estimate uses lowercase+spaces, plan uses uppercase
        AddEstimate(
            "DT-0101", "DA-UNIMP-01", PurchaseEstimateStatuses.Approved, currentVersion: 1, deletedAt: null,
            (1, "  mat-cat  ", "Tên cũ dự toán", "m", 200m),
            (1, "mat-adhoc", "Vật tư dự toán chưa mã hóa", "Bộ", 30m));

        AddPlan(
            "KH-0101", "DA-UNIMP-01", PurchasePlanStatuses.Approved, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-CAT", "Cáp đồng CVV 4x16", "Mét", 150m),
            (PurchasePlanLineTypes.Material, "MAT-ADHOC", "Vật tư KHMH", "Bộ", 20m),
            (PurchasePlanLineTypes.Material, "MAT-PLAN-ONLY", "Phụ kiện phát sinh", "Cái", 18m));

        var action = await _controller.GetInventory("DA-UNIMP-01", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var items = Assert.IsType<List<ProjectInventoryDto>>(ok.Value);

        Assert.Equal(3, items.Count);

        var catRow = Assert.Single(items, i => string.Equals(i.MaterialCode, "MAT-CAT", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("MAT-CAT", catRow.MaterialCode);
        Assert.Equal("Cáp đồng CVV 4x16", catRow.MaterialName);
        Assert.Equal("Mét", catRow.Unit);
        Assert.Equal(0m, catRow.ActualImportQty);
        Assert.Equal(200m, catRow.EstimatedQty);
        Assert.Equal(150m, catRow.PlannedPurchaseQty);
        Assert.Equal(200m, catRow.RemainingToImportQty);

        var adhocRow = Assert.Single(items, i => string.Equals(i.MaterialCode, "MAT-ADHOC", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Vật tư dự toán chưa mã hóa", adhocRow.MaterialName);
        Assert.Equal("Bộ", adhocRow.Unit);
        Assert.Equal(0m, adhocRow.ActualImportQty);
        Assert.Equal(30m, adhocRow.EstimatedQty);
        Assert.Equal(20m, adhocRow.PlannedPurchaseQty);
        Assert.Equal(30m, adhocRow.RemainingToImportQty);

        var planOnlyRow = Assert.Single(items, i => string.Equals(i.MaterialCode, "MAT-PLAN-ONLY", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Phụ kiện phát sinh", planOnlyRow.MaterialName);
        Assert.Equal("Cái", planOnlyRow.Unit);
        Assert.Equal(0m, planOnlyRow.ActualImportQty);
        Assert.Equal(0m, planOnlyRow.EstimatedQty);
        Assert.Equal(18m, planOnlyRow.PlannedPurchaseQty);
        Assert.Equal(0m, planOnlyRow.RemainingToImportQty);
    }

    [Fact]
    public async Task GetInventory_computes_RemainingToImportQty_for_partial_over_import_and_no_estimate()
    {
        SeedProjectAndMaterial("DA-REM-01", "MAT-PARTIAL", "Vật tư nhập 1 phần", "Cái");
        SeedProjectAndMaterial("DA-REM-01", "MAT-EXACT", "Vật tư nhập đủ", "Cái");
        SeedProjectAndMaterial("DA-REM-01", "MAT-OVER", "Vật tư nhập vượt dự toán", "Cái");
        SeedProjectAndMaterial("DA-REM-01", "MAT-NO-EST", "Vật tư không có dự toán", "Cái");

        _db.ProjectInventories.AddRange(
            new ProjectInventory { ProjectCode = "DA-REM-01", MaterialCode = "MAT-PARTIAL", ActualImportQty = 35m },
            new ProjectInventory { ProjectCode = "DA-REM-01", MaterialCode = "MAT-EXACT", ActualImportQty = 50m },
            new ProjectInventory { ProjectCode = "DA-REM-01", MaterialCode = "MAT-OVER", ActualImportQty = 120m },
            new ProjectInventory { ProjectCode = "DA-REM-01", MaterialCode = "MAT-NO-EST", ActualImportQty = 25m });
        _db.SaveChanges();

        AddEstimate(
            "DT-0201", "DA-REM-01", PurchaseEstimateStatuses.Approved, currentVersion: 1, deletedAt: null,
            (1, "MAT-PARTIAL", "Vật tư nhập 1 phần", "Cái", 100m),
            (1, "MAT-EXACT", "Vật tư nhập đủ", "Cái", 50m),
            (1, "MAT-OVER", "Vật tư nhập vượt dự toán", "Cái", 100m));

        AddPlan(
            "KH-0201", "DA-REM-01", PurchasePlanStatuses.Approved, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project, isLatestRevision: true, deletedAt: null,
            (PurchasePlanLineTypes.Material, "MAT-NO-EST", "Vật tư không có dự toán", "Cái", 40m));

        var action = await _controller.GetInventory("DA-REM-01", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var items = Assert.IsType<List<ProjectInventoryDto>>(ok.Value);

        var partial = Assert.Single(items, i => i.MaterialCode == "MAT-PARTIAL");
        Assert.Equal(100m, partial.EstimatedQty);
        Assert.Equal(65m, partial.RemainingToImportQty);

        var exact = Assert.Single(items, i => i.MaterialCode == "MAT-EXACT");
        Assert.Equal(50m, exact.EstimatedQty);
        Assert.Equal(0m, exact.RemainingToImportQty);

        var over = Assert.Single(items, i => i.MaterialCode == "MAT-OVER");
        Assert.Equal(100m, over.EstimatedQty);
        Assert.Equal(0m, over.RemainingToImportQty);

        var noEst = Assert.Single(items, i => i.MaterialCode == "MAT-NO-EST");
        Assert.Equal(0m, noEst.EstimatedQty);
        Assert.Equal(40m, noEst.PlannedPurchaseQty);
        Assert.Equal(0m, noEst.RemainingToImportQty);
    }
}
