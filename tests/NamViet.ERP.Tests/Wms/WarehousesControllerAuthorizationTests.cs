using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Wms;

public sealed class WarehousesControllerAuthorizationTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly WmsCatalogQueryService _catalog;

    public WarehousesControllerAuthorizationTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"wh-auth-{Guid.NewGuid():N}")
            .Options;
        _db = new WarehouseDbContext(options);
        _catalog = new WmsCatalogQueryService(_db);
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Theory]
    [InlineData(nameof(WarehousesController.List))]
    [InlineData(nameof(WarehousesController.GetById))]
    public void Read_actions_require_warehouse_or_stock_or_project_view_permissions(string actionName)
    {
        var method = typeof(WarehousesController).GetMethod(actionName, BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(method);

        var attr = method!.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(
            PermissionPolicies.AnyName("wms.warehouse_projects.view", "wms.stock.view:all", "wms.projects.view:all"),
            attr!.Policy);
    }

    [Theory]
    [InlineData(nameof(WarehousesController.Create))]
    [InlineData(nameof(WarehousesController.Update))]
    [InlineData(nameof(WarehousesController.Delete))]
    public void Write_actions_require_admin_role(string actionName)
    {
        var method = typeof(WarehousesController).GetMethod(actionName, BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(method);

        var attr = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(RolePermissionTemplates.AdminRole, attr!.Roles);
    }

    [Fact]
    public async Task Create_Update_Delete_return_ForbidResult_for_non_admin_even_with_wms_permissions()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = "WH-TEST-1",
            Code = "KHO-TEST-1",
            Name = "Kho kiểm thử",
            Status = "active",
        });
        await _db.SaveChangesAsync();

        var nonAdminClaims = PermissionCatalog.All
            .Select(p => new Claim(PermissionCatalog.ClaimType, p))
            .Append(new Claim(ClaimTypes.Role, RolePermissionTemplates.WarehouseRole))
            .ToArray();

        var controller = new WarehousesController(_db, _catalog)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(nonAdminClaims, "Test"))
                }
            }
        };

        var createResult = await controller.Create(
            new CreateWarehouseDto("KHO-NEW", "Kho mới", "Kho công ty", "HCM", "CN1", "Admin", "active"),
            CancellationToken.None);
        Assert.IsType<ForbidResult>(createResult.Result);

        var updateResult = await controller.Update(
            "WH-TEST-1",
            new UpdateWarehouseDto(null, "Tên mới", null, null, null, null, null),
            CancellationToken.None);
        Assert.IsType<ForbidResult>(updateResult.Result);

        var deleteResult = await controller.Delete("WH-TEST-1", CancellationToken.None);
        Assert.IsType<ForbidResult>(deleteResult);
    }

    [Fact]
    public async Task Create_succeeds_for_admin_user()
    {
        var controller = new WarehousesController(_db, _catalog)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.Role, RolePermissionTemplates.AdminRole)],
                        "Test"))
                }
            }
        };

        var createResult = await controller.Create(
            new CreateWarehouseDto("KHO-ADM", "Kho Admin", "Kho công ty", "HCM", "CN1", "Admin", "active"),
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(createResult.Result);
        var dto = Assert.IsType<WarehouseDto>(ok.Value);
        Assert.Equal("KHO-ADM", dto.Code);
    }
}
