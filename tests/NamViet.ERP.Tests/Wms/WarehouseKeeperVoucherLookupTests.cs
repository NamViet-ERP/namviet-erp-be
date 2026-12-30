using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Tests.Wms;

public sealed class WarehouseKeeperVoucherLookupTests
{
    private static readonly string[] ExpectedVoucherMaterialPermissions =
    [
        "wms.materials.view:all",
        "wms.exports.create",
        "wms.exports.update",
        "wms.imports.create",
        "wms.imports.update",
        "wms.transfers.create",
        "wms.export_returns.create",
        "wms.defects.create",
        "wms.stocktakes.create",
    ];

    private static readonly string[] ExpectedProjectInventoryPermissions =
    [
        "wms.projects.view:all",
        "wms.warehouse_projects.view",
        "wms.exports.create",
        "wms.exports.update",
        "wms.imports.create",
        "wms.imports.update",
        "wms.transfers.create",
        "wms.export_returns.create",
        "wms.defects.create",
        "wms.stocktakes.create",
    ];

    [Fact]
    public async Task Materials_GetAll_as_warehouse_keeper_hides_ceiling_price()
    {
        using var ctx = new WmsVoucherTestContext();
        SeedMaterial(ctx, "ONG-HDPE-D110", 250_000m);

        var keeper = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.exports.create"],
        };
        var controller = new MaterialsController(
            ctx.Db,
            new MaterialImportExcelService(ctx.Db),
            keeper);

        var action = await controller.GetAll(ct: default);

        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var paged = Assert.IsType<PagedResult<MaterialDto>>(ok.Value);
        var dto = Assert.Single(paged.Items, m => m.MaterialCode == "ONG-HDPE-D110");
        Assert.Null(dto.CeilingPrice);
    }

    [Fact]
    public async Task Materials_GetAll_as_admin_returns_ceiling_price()
    {
        using var ctx = new WmsVoucherTestContext();
        SeedMaterial(ctx, "ONG-HDPE-D110", 250_000m);

        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [],
        };
        var controller = new MaterialsController(
            ctx.Db,
            new MaterialImportExcelService(ctx.Db),
            admin);

        var action = await controller.GetAll(ct: default);

        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var paged = Assert.IsType<PagedResult<MaterialDto>>(ok.Value);
        var dto = Assert.Single(paged.Items, m => m.MaterialCode == "ONG-HDPE-D110");
        Assert.Equal(250_000m, dto.CeilingPrice);
    }

    [Fact]
    public async Task Projects_GetInventory_allows_assigned_project_and_forbids_unassigned_project_for_warehouse_keeper()
    {
        using var ctx = new WmsVoucherTestContext();
        var keeperId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        SeedProjectWithInventory(ctx, "DA-ASSIGNED", keeperId, assigned: true);
        SeedProjectWithInventory(ctx, "DA-UNASSIGNED", keeperId, assigned: false);

        var keeper = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.exports.create"],
        };
        var controller = CreateProjectsController(ctx, keeper);

        var okAction = await controller.GetInventory("DA-ASSIGNED", default);
        var ok = Assert.IsType<OkObjectResult>(okAction.Result);
        var items = Assert.IsType<List<ProjectInventoryDto>>(ok.Value);
        Assert.Single(items);
        Assert.Equal("DA-ASSIGNED", items[0].ProjectCode);

        await Assert.ThrowsAsync<ForbiddenException>(
            () => controller.GetInventory("DA-UNASSIGNED", default));
    }

    [Fact]
    public async Task Projects_GetAll_scopes_to_assigned_projects_for_warehouse_keeper_with_voucher_permission()
    {
        using var ctx = new WmsVoucherTestContext();
        var keeperId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        SeedProjectWithInventory(ctx, "DA-ASSIGNED", keeperId, assigned: true);
        SeedProjectWithInventory(ctx, "DA-UNASSIGNED", keeperId, assigned: false);

        var keeper = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.exports.create"],
        };
        var controller = CreateProjectsController(ctx, keeper);

        var action = await controller.GetAll(ct: default);
        var ok = Assert.IsType<OkObjectResult>(action.Result);
        var paged = Assert.IsType<PagedResult<ProjectDto>>(ok.Value);
        var project = Assert.Single(paged.Items);
        Assert.Equal("DA-ASSIGNED", project.ProjectCode);
    }

    [Fact]
    public void MaterialsController_GetAll_has_RequireAnyPermission_for_voucher_creation()
    {
        var method = typeof(MaterialsController).GetMethod(nameof(MaterialsController.GetAll));
        Assert.NotNull(method);

        var attr = Assert.Single(method!.GetCustomAttributes(typeof(RequireAnyPermissionAttribute), false)
            .Cast<RequireAnyPermissionAttribute>());
        Assert.Equal(PermissionPolicies.AnyName(ExpectedVoucherMaterialPermissions), attr.Policy);
    }

    [Fact]
    public void ProjectsController_GetInventory_has_RequireAnyPermission_for_voucher_creation()
    {
        var method = typeof(ProjectsController).GetMethod(nameof(ProjectsController.GetInventory));
        Assert.NotNull(method);

        var attr = Assert.Single(method!.GetCustomAttributes(typeof(RequireAnyPermissionAttribute), false)
            .Cast<RequireAnyPermissionAttribute>());
        Assert.Equal(PermissionPolicies.AnyName(ExpectedProjectInventoryPermissions), attr.Policy);
    }

    [Fact]
    public async Task Warehouse_keeper_with_operate_all_permission_can_access_unassigned_project_but_still_hides_prices()
    {
        using var ctx = new WmsVoucherTestContext();
        var keeperId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        SeedMaterial(ctx, "ONG-HDPE-D110", 250_000m);
        SeedProjectWithInventory(ctx, "DA-UNASSIGNED", keeperId, assigned: false);

        var keeper = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.exports.create", ProjectWarehouseAccessService.OperateAllProjectsPermission],
        };

        var access = new ProjectWarehouseAccessService(ctx.Db, keeper);
        Assert.True(await access.CanOperateOnProjectAsync("DA-UNASSIGNED", default));
        await access.EnsureCanOperateOnProjectAsync("DA-UNASSIGNED", default);

        var projectsController = CreateProjectsController(ctx, keeper);
        var invAction = await projectsController.GetInventory("DA-UNASSIGNED", default);
        var invOk = Assert.IsType<OkObjectResult>(invAction.Result);
        var invItems = Assert.IsType<List<ProjectInventoryDto>>(invOk.Value);
        Assert.Single(invItems);
        Assert.Equal("DA-UNASSIGNED", invItems[0].ProjectCode);

        var materialsController = new MaterialsController(
            ctx.Db,
            new MaterialImportExcelService(ctx.Db),
            keeper);
        var matAction = await materialsController.GetAll(ct: default);
        var matOk = Assert.IsType<OkObjectResult>(matAction.Result);
        var paged = Assert.IsType<PagedResult<MaterialDto>>(matOk.Value);
        var dto = Assert.Single(paged.Items, m => m.MaterialCode == "ONG-HDPE-D110");
        Assert.Null(dto.CeilingPrice);
    }

    [Fact]
    public async Task Warehouse_keeper_without_operate_all_permission_is_forbidden_on_unassigned_project()
    {
        using var ctx = new WmsVoucherTestContext();
        var keeperId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        SeedProjectWithInventory(ctx, "DA-UNASSIGNED", keeperId, assigned: false);

        var keeper = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.exports.create"],
        };

        var access = new ProjectWarehouseAccessService(ctx.Db, keeper);
        Assert.False(await access.CanOperateOnProjectAsync("DA-UNASSIGNED", default));
        await Assert.ThrowsAsync<ForbiddenException>(
            () => access.EnsureCanOperateOnProjectAsync("DA-UNASSIGNED", default));
    }

    [Fact]
    public void PermissionCatalog_includes_operate_all_and_default_warehouse_template_excludes_it()
    {
        Assert.Contains("wms.warehouse_projects.operate_all", PermissionCatalog.All);
        var warehouseDefaults = RolePermissionTemplates.ByIdentityRoleName[RolePermissionTemplates.WarehouseRole];
        Assert.DoesNotContain("wms.warehouse_projects.operate_all", warehouseDefaults);
    }

    [Fact]
    public async Task Exports_Delete_allows_assigned_or_operate_all_and_forbids_unassigned_project_for_warehouse_keeper()
    {
        using var ctx = new WmsVoucherTestContext();
        var keeperId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        SeedProjectWithInventory(ctx, "DA-ASSIGNED", keeperId, assigned: true);
        SeedProjectWithInventory(ctx, "DA-UNASSIGNED", keeperId, assigned: false);
        ctx.Db.ProjectInventories.AddRange(
            new ProjectInventory
            {
                ProjectCode = "DA-ASSIGNED",
                MaterialCode = "MAT-001",
                ActualImportQty = 100m,
            },
            new ProjectInventory
            {
                ProjectCode = "DA-UNASSIGNED",
                MaterialCode = "MAT-001",
                ActualImportQty = 100m,
            });
        ctx.Db.SaveChanges();

        var assignedExport = await ctx.Exports.CreateAsync(new CreateExportDto(
            VoucherCode: "",
            Date: "18/12/2026",
            SoCode: "SO-A",
            Customer: "Công ty A",
            WarehouseId: WmsWarehouseIds.General,
            Items: [WmsVoucherTestContext.ExportLine(1m)],
            Status: "draft",
            CreatedBy: "Thủ kho A",
            Note: "",
            Project: "DA-ASSIGNED"));

        var unassignedExport = await ctx.Exports.CreateAsync(new CreateExportDto(
            VoucherCode: "",
            Date: "18/12/2026",
            SoCode: "SO-U",
            Customer: "Công ty B",
            WarehouseId: WmsWarehouseIds.General,
            Items: [WmsVoucherTestContext.ExportLine(1m)],
            Status: "draft",
            CreatedBy: "Thủ kho A",
            Note: "",
            Project: "DA-UNASSIGNED"));

        var restrictedKeeper = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.exports.create"],
        };
        var restrictedController = new ExportsController(
            ctx.Exports,
            null!,
            new InlineValidator<CreateExportDto>(),
            new ProjectWarehouseAccessService(ctx.Db, restrictedKeeper),
            ctx.Db,
            restrictedKeeper);

        var forbiddenResult = await restrictedController.Delete(unassignedExport.Id, default);
        var forbiddenObj = Assert.IsType<ObjectResult>(forbiddenResult);
        Assert.Equal(403, forbiddenObj.StatusCode);
        Assert.NotNull(await ctx.Exports.GetByIdAsync(unassignedExport.Id));

        var assignedResult = await restrictedController.Delete(assignedExport.Id, default);
        Assert.IsType<NoContentResult>(assignedResult);
        Assert.Null(await ctx.Exports.GetByIdAsync(assignedExport.Id));

        var operateAllKeeper = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = ["wms.exports.create", ProjectWarehouseAccessService.OperateAllProjectsPermission],
        };
        var operateAllController = new ExportsController(
            ctx.Exports,
            null!,
            new InlineValidator<CreateExportDto>(),
            new ProjectWarehouseAccessService(ctx.Db, operateAllKeeper),
            ctx.Db,
            operateAllKeeper);

        var operateAllResult = await operateAllController.Delete(unassignedExport.Id, default);
        Assert.IsType<NoContentResult>(operateAllResult);
        Assert.Null(await ctx.Exports.GetByIdAsync(unassignedExport.Id));
    }

    private static ProjectsController CreateProjectsController(WmsVoucherTestContext ctx, FakeCurrentUser user) =>
        new(
            ctx.Db,
            new InventoryDomainService(ctx.Db),
            new FakeProjectBudgetService(),
            new InlineValidator<CreateProjectRequest>(),
            new InlineValidator<UpdateProjectRequest>(),
            user);

    private static void SeedMaterial(WmsVoucherTestContext ctx, string code, decimal ceilingPrice)
    {
        if (!ctx.Db.MaterialCategories.Any(c => c.Id == 100))
        {
            ctx.Db.MaterialCategories.Add(new MaterialCategory
            {
                Id = 100,
                Code = "ONGPK",
                Name = "Ống & Phụ kiện",
                Level = 2,
                IsActive = true,
            });
        }

        ctx.Db.Materials.Add(new Material
        {
            MaterialCode = code,
            MaterialName = "Ống nhựa HDPE D110",
            CategoryId = 100,
            Unit = "Cây",
            CeilingPrice = ceilingPrice,
            IsActive = true,
        });
        ctx.Db.SaveChanges();
    }

    private static void SeedProjectWithInventory(
        WmsVoucherTestContext ctx,
        string projectCode,
        Guid keeperId,
        bool assigned)
    {
        if (!ctx.Db.MaterialCategories.Any(c => c.Id == 100))
        {
            ctx.Db.MaterialCategories.Add(new MaterialCategory
            {
                Id = 100,
                Code = "ONGPK",
                Name = "Ống & Phụ kiện",
                Level = 2,
                IsActive = true,
            });
        }

        if (!ctx.Db.Materials.Any(m => m.MaterialCode == "VAT-TU-01"))
        {
            ctx.Db.Materials.Add(new Material
            {
                MaterialCode = "VAT-TU-01",
                MaterialName = "Cáp điện Cadivi CVV 3x10",
                CategoryId = 100,
                Unit = "Mét",
                IsActive = true,
            });
        }

        ctx.Db.Projects.Add(new Project
        {
            ProjectCode = projectCode,
            ProjectName = $"Dự án {projectCode}",
            ProjectType = ProjectType.Project,
            Status = ProjectStatus.Active,
        });

        ctx.Db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = projectCode,
            MaterialCode = "VAT-TU-01",
            ActualImportQty = 100m,
            ActualExportQty = 20m,
        });

        if (assigned)
        {
            ctx.Db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
            {
                ProjectCode = projectCode,
                UserId = keeperId,
                DisplayName = "Phạm Quốc Bảo",
            });
        }

        ctx.Db.SaveChanges();
    }
}
