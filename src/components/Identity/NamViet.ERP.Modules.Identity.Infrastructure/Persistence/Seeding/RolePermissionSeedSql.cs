using System.Text;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence.Seeding;

internal static class RolePermissionSeedSql
{
    public static string BuildUpSql()
    {
        var builder = new StringBuilder();

        builder.AppendLine("""
            INSERT INTO identity.roles ("Id", "Name", "NormalizedName", "ConcurrencyStamp", "Description", "Module", "IsActive")
            SELECT gen_random_uuid(), 'Staff', 'STAFF', gen_random_uuid()::text, 'Nhân viên', 'General', TRUE
            WHERE NOT EXISTS (SELECT 1 FROM identity.roles WHERE "NormalizedName" = 'STAFF');
            """);

        foreach (var (roleName, permissions) in RolePermissionTemplates.ByIdentityRoleName)
        {
            var normalized = roleName.ToUpperInvariant();
            var permissionArray = string.Join(", ", permissions.Select(p => $"'{p.Replace("'", "''")}'"));

            builder.AppendLine($"""
                INSERT INTO identity.role_claims ("RoleId", "ClaimType", "ClaimValue")
                SELECT r."Id", '{PermissionCatalog.ClaimType}', perm
                FROM identity.roles r
                CROSS JOIN unnest(ARRAY[{permissionArray}]::text[]) AS perm
                WHERE r."NormalizedName" = '{normalized}'
                  AND NOT EXISTS (
                    SELECT 1 FROM identity.role_claims rc
                    WHERE rc."RoleId" = r."Id"
                      AND rc."ClaimType" = '{PermissionCatalog.ClaimType}'
                      AND rc."ClaimValue" = perm
                  );
                """);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Preserved for backwards compatibility with existing EF Core migrations.
    /// Returns a no-op SQL comment so migrations never wipe or overwrite admin-customized role permissions.
    /// </summary>
    public static string BuildResyncSelectedRolesSql() =>
        "-- No-op: preserve admin-customized role permissions in DB.";

    /// <summary>
    /// Builds an idempotent SQL script that inserts only newly introduced permission keys for the specified roles.
    /// Future migrations adding new permissions must use this helper (<c>WHERE NOT EXISTS</c>) rather than
    /// wiping or re-seeding old template permissions, so admin-customized role permissions in the database are preserved.
    /// </summary>
    public static string BuildAdditivePermissionsSql(params (string RoleName, string[] Permissions)[] additions)
    {
        if (additions is null || additions.Length == 0)
            return "-- No-op: no additive permissions specified.";

        var builder = new StringBuilder();
        foreach (var (roleName, permissions) in additions)
        {
            if (string.IsNullOrWhiteSpace(roleName) || permissions is null || permissions.Length == 0)
                continue;

            var normalized = roleName.Trim().ToUpperInvariant().Replace("'", "''");
            var permissionArray = string.Join(", ", permissions.Select(p => $"'{p.Replace("'", "''")}'"));

            builder.AppendLine($"""
                INSERT INTO identity.role_claims ("RoleId", "ClaimType", "ClaimValue")
                SELECT r."Id", '{PermissionCatalog.ClaimType}', perm
                FROM identity.roles r
                CROSS JOIN unnest(ARRAY[{permissionArray}]::text[]) AS perm
                WHERE r."NormalizedName" = '{normalized}'
                  AND NOT EXISTS (
                    SELECT 1 FROM identity.role_claims rc
                    WHERE rc."RoleId" = r."Id"
                      AND rc."ClaimType" = '{PermissionCatalog.ClaimType}'
                      AND rc."ClaimValue" = perm
                  );
                """);
        }

        return builder.Length > 0
            ? builder.ToString()
            : "-- No-op: no additive permissions specified.";
    }

    public static string BuildDownSql() =>
        $"DELETE FROM identity.role_claims WHERE \"ClaimType\" = '{PermissionCatalog.ClaimType}';";
}
