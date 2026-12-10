using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NamViet.ERP.Modules.Identity.Application.Abstractions;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.Modules.Identity.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Authorization;

public sealed class RolePermissionPersistenceTests
{
    [Fact]
    public void BuildResyncSelectedRolesSql_never_deletes_role_claims()
    {
        var sql = RolePermissionSeedSql.BuildResyncSelectedRolesSql();

        Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("identity.role_claims", sql, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("-- No-op:", sql.TrimStart(), StringComparison.Ordinal);
    }

    [Fact]
    public void BuildAdditivePermissionsSql_inserts_only_with_where_not_exists_and_never_deletes()
    {
        var sql = RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.BodRole, ["wms.stock.view:all", "purchasing.orders.view"]));

        Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("INSERT INTO identity.role_claims", sql, StringComparison.Ordinal);
        Assert.Contains("AND NOT EXISTS", sql, StringComparison.Ordinal);
        Assert.Contains("wms.stock.view:all", sql, StringComparison.Ordinal);
        Assert.Contains("purchasing.orders.view", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RolePermissionTemplates.BodRole)]
    [InlineData(RolePermissionTemplates.DepartmentManagerRole)]
    [InlineData("Staff")]
    public async Task GetPermissionsForRoleAsync_returns_empty_when_non_admin_role_has_zero_claims(string roleName)
    {
        await using var sp = CreateServices();
        var roleManager = sp.GetRequiredService<RoleManager<ApplicationRole>>();
        var permissionService = sp.GetRequiredService<IPermissionService>();

        var role = new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = roleName,
            Description = $"Test {roleName}",
            Module = "General",
            IsActive = true
        };

        var createResult = await roleManager.CreateAsync(role);
        Assert.True(createResult.Succeeded);

        var permissions = await permissionService.GetPermissionsForRoleAsync(role);
        Assert.Empty(permissions);
    }

    [Fact]
    public async Task SetRolePermissionsAsync_followed_by_GetPermissionsForRoleAsync_preserves_custom_additions_and_removals()
    {
        await using var sp = CreateServices();
        var roleManager = sp.GetRequiredService<RoleManager<ApplicationRole>>();
        var permissionService = sp.GetRequiredService<IPermissionService>();

        var role = new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = RolePermissionTemplates.DepartmentManagerRole,
            Description = "Department Manager",
            Module = "General",
            IsActive = true
        };

        var createResult = await roleManager.CreateAsync(role);
        Assert.True(createResult.Succeeded);

        // Template has core.profile.view and purchasing.plans.approve_l1, but NOT purchasing.payments.pay.
        // Simulate Admin removing core.profile.view & purchasing.plans.approve_l1, and adding purchasing.payments.pay.
        string[] customPermissions =
        [
            "wms.stock.view:all",
            "purchasing.payments.pay"
        ];

        await permissionService.SetRolePermissionsAsync(role, customPermissions);

        var loaded = await permissionService.GetPermissionsForRoleAsync(role);

        Assert.Equal(2, loaded.Count);
        Assert.Contains("wms.stock.view:all", loaded);
        Assert.Contains("purchasing.payments.pay", loaded);
        Assert.DoesNotContain("core.profile.view", loaded);
        Assert.DoesNotContain("purchasing.plans.approve_l1", loaded);

        // Clearing all permissions for a non-Admin role must remain empty (no template resurrection)
        await permissionService.SetRolePermissionsAsync(role, []);
        var afterClear = await permissionService.GetPermissionsForRoleAsync(role);
        Assert.Empty(afterClear);
    }

    [Fact]
    public async Task GetPermissionsForRoleAsync_returns_all_catalog_permissions_for_admin_role()
    {
        await using var sp = CreateServices();
        var roleManager = sp.GetRequiredService<RoleManager<ApplicationRole>>();
        var permissionService = sp.GetRequiredService<IPermissionService>();

        var adminRole = new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = RolePermissionTemplates.AdminRole,
            Description = "Administrator",
            Module = "Admin",
            IsActive = true
        };

        var createResult = await roleManager.CreateAsync(adminRole);
        Assert.True(createResult.Succeeded);

        var permissions = await permissionService.GetPermissionsForRoleAsync(adminRole);

        Assert.Equal(PermissionCatalog.All.Count, permissions.Count);
        foreach (var expected in PermissionCatalog.All)
        {
            Assert.Contains(expected, permissions);
        }
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<IdentityDbContext>(options =>
            options.UseInMemoryDatabase($"role-perms-{Guid.NewGuid():N}"));
        services
            .AddIdentity<ApplicationUser, ApplicationRole>()
            .AddEntityFrameworkStores<IdentityDbContext>();
        services.AddScoped<IPermissionService, PermissionService>();
        return services.BuildServiceProvider();
    }
}
