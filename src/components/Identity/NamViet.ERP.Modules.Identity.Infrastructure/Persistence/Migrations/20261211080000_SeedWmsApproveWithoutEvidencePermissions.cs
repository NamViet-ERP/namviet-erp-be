using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;
using NamViet.ERP.SharedKernel.Authorization;

#nullable disable

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Migrations;

/// <summary>
/// Phân quyền duyệt thực tế Nhập kho / Xuất kho không cần chứng từ (*).
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261211080000_SeedWmsApproveWithoutEvidencePermissions")]
public class SeedWmsApproveWithoutEvidencePermissions : Migration
{
    private const string ImportApproveWithoutEvidence = "wms.imports.approve_without_evidence";
    private const string ExportApproveWithoutEvidence = "wms.exports.approve_without_evidence";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RolePermissionSeedSql.BuildAdditivePermissionsSql(
            (RolePermissionTemplates.AdminRole, [ImportApproveWithoutEvidence, ExportApproveWithoutEvidence])));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Additive permission seed — keep claims.
    }
}
