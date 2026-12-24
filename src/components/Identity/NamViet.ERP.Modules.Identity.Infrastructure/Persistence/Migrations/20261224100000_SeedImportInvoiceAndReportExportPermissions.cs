using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Cấp quyền cập nhật hóa đơn nhập kho (wms.imports.invoice) và xuất báo cáo kho (wms.reports.export) cho Kế toán/Admin.
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261224100000_SeedImportInvoiceAndReportExportPermissions")]
public class SeedImportInvoiceAndReportExportPermissions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, ["wms.imports.invoice"]),
            (RolePermissionTemplates.AccountantRole, ["wms.imports.invoice", "wms.reports.export"])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
