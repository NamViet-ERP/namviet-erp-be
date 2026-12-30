using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Cấp quyền thao tác mọi kho dự án (<c>wms.warehouse_projects.operate_all</c>) cho các vai trò
/// non-Warehouse_Keeper đã có quyền vận hành/xem mua hàng hoặc kho trong DB mà không ghi đè role_claims hiện hữu.
/// </summary>
public partial class SeedOperateAllProjectsForNonKeeperRoles : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        var claimType = PermissionCatalog.ClaimType;
        var keeperNormalized = RolePermissionTemplates.WarehouseRole.ToUpperInvariant();

        migrationBuilder.Sql($"""
            INSERT INTO identity.role_claims ("RoleId", "ClaimType", "ClaimValue")
            SELECT r."Id", '{claimType}', 'wms.warehouse_projects.operate_all'
            FROM identity.roles r
            WHERE COALESCE(r."NormalizedName", '') <> '{keeperNormalized}'
              AND EXISTS (
                SELECT 1 FROM identity.role_claims existing
                WHERE existing."RoleId" = r."Id"
                  AND existing."ClaimType" = '{claimType}'
                  AND existing."ClaimValue" IN (
                    'purchasing.plans.view',
                    'purchasing.orders.view',
                    'wms.imports.create',
                    'wms.reports.view:all',
                    'wms.projects.view:all'
                  )
              )
              AND NOT EXISTS (
                SELECT 1 FROM identity.role_claims rc
                WHERE rc."RoleId" = r."Id"
                  AND rc."ClaimType" = '{claimType}'
                  AND rc."ClaimValue" = 'wms.warehouse_projects.operate_all'
              );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
