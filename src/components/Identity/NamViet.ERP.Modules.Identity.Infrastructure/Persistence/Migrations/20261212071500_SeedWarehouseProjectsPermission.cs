using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Phân quyền độc lập Xem kho dự án (wms.warehouse_projects.view).
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261212071500_SeedWarehouseProjectsPermission")]
public class SeedWarehouseProjectsPermission : Migration
{
    private const string WarehouseProjectsView = "wms.warehouse_projects.view";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.WarehouseRole, [WarehouseProjectsView]),
            (RolePermissionTemplates.AdminRole, [WarehouseProjectsView]),
            (RolePermissionTemplates.BodRole, [WarehouseProjectsView]),
            (RolePermissionTemplates.PmRole, [WarehouseProjectsView]),
            (RolePermissionTemplates.DepartmentManagerRole, [WarehouseProjectsView])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
