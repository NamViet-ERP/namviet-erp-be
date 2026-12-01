using System.Security.Claims;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Infrastructure.Authorization;

public static class AdminRoleCheck
{
    public static bool IsAdmin(ICurrentUser? currentUser, ClaimsPrincipal? user)
    {
        return (currentUser != null && (currentUser.IsInRole("Admin")
                || currentUser.IsInRole(RolePermissionTemplates.AdminRole)
                || currentUser.Roles.Any(r => r.Equals("admin", StringComparison.OrdinalIgnoreCase))
                || currentUser.Roles.Any(r => r.Equals("administrator", StringComparison.OrdinalIgnoreCase))))
            || (user != null && (user.IsInRole("Admin")
                || user.IsInRole(RolePermissionTemplates.AdminRole)
                || user.FindAll(ClaimTypes.Role).Any(c =>
                    c.Value.Equals("admin", StringComparison.OrdinalIgnoreCase)
                    || c.Value.Equals("administrator", StringComparison.OrdinalIgnoreCase))));
    }
}
