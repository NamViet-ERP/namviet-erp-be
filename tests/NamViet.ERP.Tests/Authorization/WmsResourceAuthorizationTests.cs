using System.Reflection;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Authorization;

public class WmsResourceAuthorizationTests
{
    public static TheoryData<Type, string, string> ProtectedActions => new()
    {
        { typeof(MaterialsController), nameof(MaterialsController.GetAll), "wms.materials.view:all" },
        { typeof(MaterialsController), nameof(MaterialsController.GetById), "wms.materials.view:all" },
        { typeof(MaterialsController), nameof(MaterialsController.Create), "wms.materials.create" },
        { typeof(MaterialsController), nameof(MaterialsController.Update), "wms.materials.update" },
    };

    [Theory]
    [MemberData(nameof(ProtectedActions))]
    public void Action_requires_catalogued_permission(Type controller, string action, string permission)
    {
        var method = controller.GetMethod(action, BindingFlags.Instance | BindingFlags.Public);
        var attribute = method?.GetCustomAttribute<RequirePermissionAttribute>();

        if (attribute is not null)
        {
            Assert.Equal(permission, attribute.Permission);
            Assert.True(PermissionCatalog.IsValid(permission));
            return;
        }

        var anyAttribute = method?.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(anyAttribute);
        Assert.NotNull(anyAttribute.Policy);
        Assert.StartsWith(PermissionPolicies.AnyPrefix, anyAttribute.Policy);

        var allowedPermissions = anyAttribute.Policy[PermissionPolicies.AnyPrefix.Length..]
            .Split(';', StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains(permission, allowedPermissions);
        foreach (var allowedPermission in allowedPermissions)
            Assert.True(PermissionCatalog.IsValid(allowedPermission));
    }

    [Fact]
    public void Warehouse_keeper_receives_new_resource_permissions()
    {
        var permissions = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.WarehouseRole);

        foreach (var permission in ProtectedActions.Select(row => (string)row[2]).Distinct())
            Assert.Contains(permission, permissions);
    }
}
