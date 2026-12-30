using System.Reflection;
using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Warehouse;

public class ProjectsControllerAuthorizationTests
{
    private class TestCurrentUser : ICurrentUser
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Procurement Staff";
        public string Email { get; set; } = "procurement@namviet.vn";
        public string EmployeeCode => "NV-CU01";
        public int? EmployeeId => 10;
        public bool IsAuthenticated => true;
        public IReadOnlyList<string> Roles { get; set; } = [];
        public IReadOnlyList<string> Permissions { get; set; } = [];
        public ClaimsPrincipal Principal => new();

        public bool IsInRole(string role) => Roles.Contains(role);
        public bool HasPermission(string permission) => Permissions.Contains(permission);
        public bool HasAllPermissions(params string[] permissions) => permissions.All(p => Permissions.Contains(p));
        public bool HasAnyPermission(params string[] permissions) => permissions.Any(p => Permissions.Contains(p));
    }

    [Theory]
    [InlineData(nameof(ProjectsController.GetAll))]
    [InlineData(nameof(ProjectsController.GetById))]
    [InlineData(nameof(ProjectsController.GetPersonnel))]
    public void Project_read_actions_allow_purchasing_plan_permissions(string actionName)
    {
        var method = typeof(ProjectsController).GetMethod(actionName);
        Assert.NotNull(method);

        var anyAttr = method.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(anyAttr);

        // Verify policy contains both wms.projects.view:all and purchasing plan permissions
        var policy = anyAttr.Policy;
        Assert.NotNull(policy);
        Assert.Contains("wms.projects.view:all", policy);
        Assert.Contains("purchasing.plans.create", policy);
        Assert.Contains("purchasing.plans.view", policy);
    }

    [Theory]
    [InlineData(nameof(ProjectsController.GetAll))]
    [InlineData(nameof(ProjectsController.GetById))]
    [InlineData(nameof(ProjectsController.GetInventory))]
    [InlineData(nameof(ProjectsController.GetLedger))]
    public void Project_warehouse_view_actions_allow_wms_warehouse_projects_view(string actionName)
    {
        var method = typeof(ProjectsController).GetMethod(actionName);
        Assert.NotNull(method);

        var anyAttr = method.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(anyAttr);

        var policy = anyAttr.Policy;
        Assert.NotNull(policy);
        Assert.Contains("wms.projects.view:all", policy);
        Assert.Contains("wms.warehouse_projects.view", policy);
        Assert.DoesNotContain("wms.stock.view:all", policy);
    }

    [Theory]
    [InlineData("Kho hàng", true)]
    [InlineData("Kho hang", true)]
    [InlineData("Thủ kho", true)]
    [InlineData("Cung ứng", true)]
    [InlineData("Cung ung", true)]
    [InlineData("Procurement", true)]
    [InlineData("Procurement_Lead", true)]
    [InlineData("Admin", true)]
    [InlineData("Hệ thống", true)]
    [InlineData("Kế toán", true)]
    [InlineData("khohang@namviet.com", true)]
    [InlineData("admin@namviet.com", true)]
    [InlineData("Nguyễn Văn Khoa", false)]
    [InlineData("Trần Thị Mai An", false)]
    [InlineData("Lê Hoàng Long", false)]
    [InlineData("Phạm Quốc Bảo", false)]
    public void IsSystemRoleAccount_identifies_system_accounts_correctly(string name, bool expectedIsSystem)
    {
        var actual = ProjectsController.IsSystemRoleAccount(name);
        Assert.Equal(expectedIsSystem, actual);
    }

    [Fact]
    public async Task ProjectWarehouseAccessService_uses_pure_positive_operate_all_and_assignment_without_role_hardcoding()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var db = new WarehouseDbContext(options);

        var assignedUserId = Guid.NewGuid();
        var unassignedUserId = Guid.NewGuid();
        db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-2026-001",
            UserId = assignedUserId,
            DisplayName = "Thủ kho A",
        });
        await db.SaveChangesAsync();

        // 1. User with wms.warehouse_projects.operate_all (even with WarehouseRole or custom role) is unrestricted
        var operateAllUser = new TestCurrentUser
        {
            Id = unassignedUserId,
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = [ProjectWarehouseAccessService.OperateAllProjectsPermission],
        };
        var operateAllSvc = new ProjectWarehouseAccessService(db, operateAllUser);
        Assert.True(operateAllSvc.IsUnrestricted);
        Assert.Null(await operateAllSvc.GetScopedProjectCodesOrNullAsync(CancellationToken.None));
        Assert.True(await operateAllSvc.CanOperateOnProjectAsync("DA-2026-001", CancellationToken.None));
        Assert.True(await operateAllSvc.CanOperateOnProjectAsync("DA-2026-999", CancellationToken.None));

        // 2. Unassigned user without operate_all (even with PM or Procurement role) is scoped & restricted
        var restrictedPmRoleUser = new TestCurrentUser
        {
            Id = unassignedUserId,
            Roles = [RolePermissionTemplates.PmRole, RolePermissionTemplates.ProcurementRole],
            Permissions = [],
        };
        var restrictedSvc = new ProjectWarehouseAccessService(db, restrictedPmRoleUser);
        Assert.False(restrictedSvc.IsUnrestricted);
        var emptyScoped = await restrictedSvc.GetScopedProjectCodesOrNullAsync(CancellationToken.None);
        Assert.NotNull(emptyScoped);
        Assert.Empty(emptyScoped);
        Assert.False(await restrictedSvc.CanOperateOnProjectAsync("DA-2026-001", CancellationToken.None));

        // 3. Assigned user without operate_all can operate only on assigned projects (regardless of role name)
        var assignedCustomRoleUser = new TestCurrentUser
        {
            Id = assignedUserId,
            Roles = ["Custom_Warehouse_Op"],
            Permissions = [],
        };
        var assignedSvc = new ProjectWarehouseAccessService(db, assignedCustomRoleUser);
        Assert.False(assignedSvc.IsUnrestricted);
        var assignedScoped = await assignedSvc.GetScopedProjectCodesOrNullAsync(CancellationToken.None);
        Assert.NotNull(assignedScoped);
        Assert.Equal(["DA-2026-001"], assignedScoped.ToArray());
        Assert.True(await assignedSvc.CanOperateOnProjectAsync("DA-2026-001", CancellationToken.None));
        Assert.False(await assignedSvc.CanOperateOnProjectAsync("DA-2026-999", CancellationToken.None));
    }

    [Fact]
    public void PriceVisibility_obeys_wms_prices_view_purely_for_warehouse_keeper_and_custom_roles()
    {
        var keeperWithoutPerm = new TestCurrentUser
        {
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = [],
        };
        var keeperWithPerm = new TestCurrentUser
        {
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = [PriceVisibility.Permission],
        };
        var customWithPerm = new TestCurrentUser
        {
            Roles = ["Custom_Cost_Analyst"],
            Permissions = [PriceVisibility.Permission],
        };
        var customWithoutPerm = new TestCurrentUser
        {
            Roles = ["Custom_Cost_Analyst"],
            Permissions = [],
        };
        var adminWithoutClaim = new TestCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [],
        };

        Assert.False(PriceVisibility.CanViewPrices(keeperWithoutPerm));
        Assert.True(PriceVisibility.CanViewPrices(keeperWithPerm));
        Assert.True(PriceVisibility.CanViewPrices(customWithPerm));
        Assert.False(PriceVisibility.CanViewPrices(customWithoutPerm));
        Assert.True(PriceVisibility.CanViewPrices(adminWithoutClaim));

        var keeperPrincipalWithPerm = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, RolePermissionTemplates.WarehouseRole),
            new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission),
        ], "Test"));
        var customPrincipalWithPerm = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, "Custom_Cost_Analyst"),
            new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission),
        ], "Test"));
        var customPrincipalWithoutPerm = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, "Custom_Cost_Analyst"),
        ], "Test"));

        Assert.True(PriceVisibility.CanViewPrices(keeperPrincipalWithPerm));
        Assert.True(PriceVisibility.CanViewPrices(customPrincipalWithPerm));
        Assert.False(PriceVisibility.CanViewPrices(customPrincipalWithoutPerm));
    }

    [Fact]
    public void UpdateWarehouseConfig_requires_wms_warehouse_projects_update_permission()
    {
        var method = typeof(ProjectsController).GetMethod(
            nameof(ProjectsController.UpdateWarehouseConfig),
            BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(method);

        var httpPatch = method.GetCustomAttribute<HttpPatchAttribute>();
        Assert.NotNull(httpPatch);
        Assert.Equal("{code}/warehouse-config", httpPatch.Template);

        var attr = method.GetCustomAttribute<RequirePermissionAttribute>();
        Assert.NotNull(attr);
        Assert.Equal("wms.warehouse_projects.update", attr.Permission);
        Assert.NotEqual("wms.projects.update", attr.Permission);
        Assert.True(PermissionCatalog.IsValid(attr.Permission));

        Assert.Contains("wms.warehouse_projects.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AdminRole));
        Assert.DoesNotContain("wms.warehouse_projects.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.WarehouseRole));
    }

    private static ProjectsController CreateController(WarehouseDbContext db, ClaimsPrincipal user) =>
        new(
            db,
            null!,
            new ProjectBudgetService(db),
            new CreateProjectValidator(),
            new InlineValidator<UpdateProjectRequest>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user }
            }
        };

    [Fact]
    public async Task GetLedger_masks_TotalValue_to_null_when_user_lacks_price_visibility()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var db = new WarehouseDbContext(options);

        db.Projects.Add(new Project
        {
            ProjectCode = "DA-2026-001",
            ProjectName = "Dự án Hạ tầng Nam Việt"
        });
        db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-2026-001",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-2026-001",
            CreatedById = Guid.NewGuid(),
            CreatedByName = "Nguyễn Văn A",
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-2026-001",
                    MaterialCode = "VT-THEP-01",
                    Quantity = 10m,
                    PlannedQuantity = 10m,
                    UnitPrice = 150_000m
                }
            ]
        });
        await db.SaveChangesAsync();

        var warehouseKeeper = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, RolePermissionTemplates.WarehouseRole)],
            "Test"));
        var controllerWithoutPrice = CreateController(db, warehouseKeeper);

        var hiddenResult = await controllerWithoutPrice.GetLedger("DA-2026-001", CancellationToken.None);
        var hiddenOk = Assert.IsType<OkObjectResult>(hiddenResult.Result);
        var hiddenEntries = Assert.IsType<List<ProjectLedgerEntryDto>>(hiddenOk.Value);
        var hiddenEntry = Assert.Single(hiddenEntries);
        Assert.Null(hiddenEntry.TotalValue);

        var priceViewer = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission)],
            "Test"));
        var controllerWithPrice = CreateController(db, priceViewer);

        var visibleResult = await controllerWithPrice.GetLedger("DA-2026-001", CancellationToken.None);
        var visibleOk = Assert.IsType<OkObjectResult>(visibleResult.Result);
        var visibleEntries = Assert.IsType<List<ProjectLedgerEntryDto>>(visibleOk.Value);
        var visibleEntry = Assert.Single(visibleEntries);
        Assert.Equal(1_500_000m, visibleEntry.TotalValue);
    }

    [Fact]
    public async Task GetCostBreakdown_returns_Forbid_when_user_lacks_price_visibility()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var db = new WarehouseDbContext(options);

        db.Projects.Add(new Project
        {
            ProjectCode = "DA-2026-001",
            ProjectName = "Dự án Hạ tầng Nam Việt"
        });
        await db.SaveChangesAsync();

        var userWithoutPrice = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, RolePermissionTemplates.WarehouseRole)],
            "Test"));
        var controller = CreateController(db, userWithoutPrice);

        var result = await controller.GetCostBreakdown("DA-2026-001", CancellationToken.None);
        Assert.IsType<ForbidResult>(result.Result);
    }
}
