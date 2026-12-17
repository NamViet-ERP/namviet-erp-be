using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Xóa quyền kế thừa cũ purchasing.orders.approve khỏi role_claims (đã chuyển sang duyệt PO 2 cấp).
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261217143000_RemoveLegacyPurchaseOrderApprovePermission")]
public class RemoveLegacyPurchaseOrderApprovePermission : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DELETE FROM identity.role_claims
            WHERE "ClaimType" = 'permission' AND "ClaimValue" = 'purchasing.orders.approve';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Legacy permission cleanup — do not re-seed removed claim.
    }
}
