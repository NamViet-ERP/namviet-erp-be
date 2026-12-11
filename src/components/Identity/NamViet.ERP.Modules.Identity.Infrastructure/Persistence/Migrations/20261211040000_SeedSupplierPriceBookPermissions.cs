using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Sổ giá nhà cung cấp (Gói 2): thêm quyền purchasing.supplier_price_book.view / create / approve.
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261211040000_SeedSupplierPriceBookPermissions")]
public class SeedSupplierPriceBookPermissions : Migration
{
    private const string ViewPerm = "purchasing.supplier_price_book.view";
    private const string CreatePerm = "purchasing.supplier_price_book.create";
    private const string ApprovePerm = "purchasing.supplier_price_book.approve";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, [ViewPerm, CreatePerm, ApprovePerm]),
            (RolePermissionTemplates.BodRole, [ViewPerm, CreatePerm, ApprovePerm]),
            (RolePermissionTemplates.DepartmentManagerRole, [ViewPerm, CreatePerm, ApprovePerm]),
            (RolePermissionTemplates.ProcurementRole, [ViewPerm, CreatePerm]),
            (RolePermissionTemplates.ProcurementLeadRole, [ViewPerm, CreatePerm]),
            (RolePermissionTemplates.ProjectRole, [ViewPerm, CreatePerm]),
            (RolePermissionTemplates.ProcurementBossRole, [ViewPerm]),
            (RolePermissionTemplates.AccountantRole, [ViewPerm])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
