using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Sổ giá chào thầu & Phân tích: thêm 5 quyền con theo tab/mục để Admin bật/tắt độc lập.
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261214070000_SeedPriceBookTabPermissions")]
public class SeedPriceBookTabPermissions : Migration
{
    private static readonly string[] TabPermissions =
    [
        "purchasing.pricebook.items.view",
        "purchasing.pricebook.matrix.view",
        "purchasing.pricebook.groups.view",
        "purchasing.pricebook.estimates.view",
        "purchasing.pricebook.margins.view",
    ];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, TabPermissions),
            (RolePermissionTemplates.BodRole, TabPermissions),
            (RolePermissionTemplates.DepartmentManagerRole, TabPermissions),
            (RolePermissionTemplates.AccountantRole, TabPermissions),
            (RolePermissionTemplates.ProcurementRole, TabPermissions),
            (RolePermissionTemplates.ProcurementLeadRole, TabPermissions),
            (RolePermissionTemplates.ProcurementBossRole, TabPermissions),
            (RolePermissionTemplates.ProjectRole, TabPermissions)));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
