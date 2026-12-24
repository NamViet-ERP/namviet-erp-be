using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Cấp quyền xác nhận đã xuất hóa đơn nhập kho (wms.imports.invoice_confirm) cho Admin/Kế toán.
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261224140000_SeedImportInvoiceConfirmPermission")]
public class SeedImportInvoiceConfirmPermission : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, ["wms.imports.invoice_confirm"]),
            (RolePermissionTemplates.AccountantRole, ["wms.imports.invoice_confirm"])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
