using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NamViet.ERP.Api.Controllers.Admin;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Admin;

public sealed class AdminMaintenanceGateTests : IDisposable
{
    private readonly WarehouseDbContext _db;

    public AdminMaintenanceGateTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"admin-maint-{Guid.NewGuid():N}")
            .Options;
        _db = new WarehouseDbContext(options);
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public void All_18_ClearAll_endpoints_carry_AdminMaintenanceClearGate_attribute()
    {
        var apiAssembly = typeof(AdminMaintenanceController).Assembly;
        var clearAllActions = apiAssembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes<HttpDeleteAttribute>()
                .Any(a => string.Equals(a.Template, "clear-all", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.Equal(18, clearAllActions.Count);
        foreach (var action in clearAllActions)
        {
            var gate = action.GetCustomAttribute<AdminMaintenanceClearGateAttribute>();
            Assert.True(
                gate is not null,
                $"Controller action {action.DeclaringType?.Name}.{action.Name} missing [AdminMaintenanceClearGate].");
        }
    }

    [Fact]
    public async Task ClearGateFilter_BlocksWith403AndDoesNotDeleteData_WhenEnableClearAllIsFalse()
    {
        _db.MaterialCategories.Add(new MaterialCategory
        {
            Code = "CAT-KEEP",
            Name = "Nhóm giữ nguyên",
            Level = 1,
            IsActive = true,
        });
        await _db.SaveChangesAsync();

        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [.. PermissionCatalog.All],
        };
        var ctrl = new CategoriesController(_db, admin);
        var services = new ServiceCollection()
            .Configure<AdminMaintenanceOptions>(o => o.EnableClearAll = false)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var executingContext = new ActionExecutingContext(
            actionContext,
            new List<IFilterMetadata>(),
            new Dictionary<string, object?>(),
            ctrl);

        var gate = new AdminMaintenanceClearGateAttribute();
        var actionCalled = false;
        await gate.OnActionExecutionAsync(executingContext, async () =>
        {
            actionCalled = true;
            var actionRes = await ctrl.ClearAll(CancellationToken.None);
            return new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), ctrl)
            {
                Result = actionRes.Result ?? actionRes.Value as IActionResult,
            };
        });

        Assert.False(actionCalled);
        var objResult = Assert.IsType<ObjectResult>(executingContext.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, objResult.StatusCode);
        Assert.Equal(AdminMaintenanceClearGateAttribute.DisabledMessage, objResult.Value);
        Assert.Single(await _db.MaterialCategories.ToListAsync());
    }

    [Fact]
    public async Task ClearGateFilter_AllowsExecution_WhenEnableClearAllIsTrue()
    {
        _db.MaterialCategories.Add(new MaterialCategory
        {
            Code = "CAT-DEL",
            Name = "Nhóm xóa được",
            Level = 1,
            IsActive = true,
        });
        await _db.SaveChangesAsync();

        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [.. PermissionCatalog.All],
        };
        var ctrl = new CategoriesController(_db, admin);
        var services = new ServiceCollection()
            .Configure<AdminMaintenanceOptions>(o => o.EnableClearAll = true)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        ctrl.ControllerContext = new ControllerContext { HttpContext = httpContext };
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var executingContext = new ActionExecutingContext(
            actionContext,
            new List<IFilterMetadata>(),
            new Dictionary<string, object?>(),
            ctrl);

        var gate = new AdminMaintenanceClearGateAttribute();
        IActionResult? actionResult = null;
        await gate.OnActionExecutionAsync(executingContext, async () =>
        {
            var res = await ctrl.ClearAll(CancellationToken.None);
            actionResult = res.Result;
            return new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), ctrl)
            {
                Result = res.Result,
            };
        });

        Assert.Null(executingContext.Result);
        Assert.IsType<OkObjectResult>(actionResult);
        Assert.Empty(await _db.MaterialCategories.ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MaintenanceStatus_ReturnsConfiguredFlagForAdmin_AndForbidsNonAdmin(bool enableClearAll)
    {
        var opts = Options.Create(new AdminMaintenanceOptions { EnableClearAll = enableClearAll });

        var admin = new FakeCurrentUser { Roles = [RolePermissionTemplates.AdminRole] };
        var adminCtrl = new AdminMaintenanceController(admin, opts)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var ok = Assert.IsType<OkObjectResult>(adminCtrl.Status().Result);
        var dto = Assert.IsType<AdminMaintenanceStatusDto>(ok.Value);
        Assert.Equal(enableClearAll, dto.EnableClearAll);

        var nonAdmin = new FakeCurrentUser { Roles = [RolePermissionTemplates.WarehouseRole] };
        var nonAdminCtrl = new AdminMaintenanceController(nonAdmin, opts)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        Assert.IsType<ForbidResult>(nonAdminCtrl.Status().Result);
    }

    [Fact]
    public void Appsettings_DisableClearAllInProduction_AndEnableInDefaultAndDevelopment()
    {
        var apiDir = FindApiProjectDirectory();
        using var prodDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(apiDir, "appsettings.Production.json")));
        using var devDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(apiDir, "appsettings.Development.json")));
        using var baseDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(apiDir, "appsettings.json")));

        Assert.False(prodDoc.RootElement.GetProperty("AdminMaintenance").GetProperty("EnableClearAll").GetBoolean());
        Assert.True(devDoc.RootElement.GetProperty("AdminMaintenance").GetProperty("EnableClearAll").GetBoolean());
        Assert.True(baseDoc.RootElement.GetProperty("AdminMaintenance").GetProperty("EnableClearAll").GetBoolean());
    }

    private static string FindApiProjectDirectory([CallerFilePath] string callerFilePath = "")
    {
        var startDirs = new[]
        {
            AppContext.BaseDirectory,
            Path.GetDirectoryName(callerFilePath),
            Directory.GetCurrentDirectory(),
        };

        foreach (var start in startDirs)
        {
            if (string.IsNullOrWhiteSpace(start))
                continue;
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "ApiHost", "NamViet.ERP.Api");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate src/ApiHost/NamViet.ERP.Api.");
    }
}
