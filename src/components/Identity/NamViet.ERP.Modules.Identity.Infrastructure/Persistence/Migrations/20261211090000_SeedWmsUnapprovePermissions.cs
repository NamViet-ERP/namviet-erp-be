using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Phân quyền hủy duyệt thực tế Nhập kho / Xuất kho.
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261211090000_SeedWmsUnapprovePermissions")]
public class SeedWmsUnapprovePermissions : Migration
{
    private const string ImportUnapprove = "wms.imports.unapprove";
    private const string ExportUnapprove = "wms.exports.unapprove";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, [ImportUnapprove, ExportUnapprove])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
