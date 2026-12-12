using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Phân quyền Cấu hình kho dự án (wms.warehouse_projects.update) chỉ dành cho Admin.
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261212084000_SeedAdminWarehouseConfigPermission")]
public class SeedAdminWarehouseConfigPermission : Migration
{
    private const string WmsWarehouseProjectsUpdate = "wms.warehouse_projects.update";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, [WmsWarehouseProjectsUpdate])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
