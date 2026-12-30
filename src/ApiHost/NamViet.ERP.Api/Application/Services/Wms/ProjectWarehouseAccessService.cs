using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Application.Services.Wms;

/// <summary>
/// Pure positive RBAC:
/// - Admin hoặc user có quyền <c>wms.warehouse_projects.operate_all</c>: thao tác mọi kho dự án.
/// - Các user khác không có <c>wms.warehouse_projects.operate_all</c>: chỉ thao tác trên dự án được gán trong project_warehouse_keepers.
/// </summary>
public sealed class ProjectWarehouseAccessService(
    WarehouseDbContext db,
    ICurrentUser currentUser)
{
    public const string OperateAllProjectsPermission = "wms.warehouse_projects.operate_all";

    public bool IsUnrestricted =>
        AdminRoleCheck.IsAdmin(currentUser, null)
        || currentUser.HasPermission(OperateAllProjectsPermission);

    public async Task<bool> CanOperateOnProjectAsync(string projectCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode)) return false;
        if (IsUnrestricted) return true;

        return await db.ProjectWarehouseKeepers.AsNoTracking()
            .AnyAsync(k => k.ProjectCode == projectCode && k.UserId == currentUser.Id, ct);
    }

    public async Task EnsureCanOperateOnProjectAsync(string projectCode, CancellationToken ct = default)
    {
        if (await CanOperateOnProjectAsync(projectCode, ct)) return;
        throw new ForbiddenException(
            $"Bạn không được gán phụ trách kho dự án '{projectCode}'.");
    }

    /// <summary>null = không lọc; empty = chưa được gán dự án nào.</summary>
    public async Task<HashSet<string>?> GetScopedProjectCodesOrNullAsync(CancellationToken ct = default)
    {
        if (IsUnrestricted) return null;

        var codes = await db.ProjectWarehouseKeepers.AsNoTracking()
            .Where(k => k.UserId == currentUser.Id)
            .Select(k => k.ProjectCode)
            .ToListAsync(ct);
        return codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
