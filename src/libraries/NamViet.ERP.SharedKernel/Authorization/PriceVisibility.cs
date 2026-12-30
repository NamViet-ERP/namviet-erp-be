using System.Security.Claims;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.SharedKernel.Authorization;

/// <summary>
/// Single rule for "may this user see money on warehouse screens".
/// Admin bypasses; all non-Admin roles (including <see cref="RolePermissionTemplates.WarehouseRole"/>
/// and custom roles) are governed purely by the <see cref="Permission"/> claim.
/// Every controller and service must go through here — do not re-derive the rule.
/// </summary>
public static class PriceVisibility
{
    public const string Permission = "wms.prices.view";

    public static bool CanViewPrices(ICurrentUser user)
    {
        if (user.IsInRole(RolePermissionTemplates.AdminRole))
            return true;
        return user.HasPermission(Permission);
    }

    public static bool CanViewPrices(ClaimsPrincipal? user)
    {
        if (user is null)
            return false;
        if (user.IsInRole(RolePermissionTemplates.AdminRole))
            return true;
        return user.HasClaim(PermissionCatalog.ClaimType, Permission);
    }

    /// <summary>Zero out a money value the caller is not allowed to read.</summary>
    public static decimal Mask(bool canViewPrices, decimal value) => canViewPrices ? value : 0m;
}
