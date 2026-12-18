using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Phân quyền hủy phiếu xuất kho dự kiến (Pending).
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261218161500_SeedExportCancelPendingPermission")]
public class SeedExportCancelPendingPermission : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, ["wms.exports.cancel_pending"])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
