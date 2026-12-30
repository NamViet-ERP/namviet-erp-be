using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Admin;
using NamViet.ERP.Api.Controllers.Admin;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Admin;

public class AdminErrorLogsControllerTests : IDisposable
{
    private readonly IdentityDbContext _db;

    public AdminErrorLogsControllerTests()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new IdentityDbContext(options);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task NonAdmin_receives_Forbid_on_all_endpoints()
    {
        var log = SeedLog("ERR-1203-AAAA", "ERR_UNHANDLED_500", 500, isResolved: false);
        await _db.SaveChangesAsync();

        var ctrl = CreateController(CreateUser(isAdmin: false));

        Assert.IsType<ForbidResult>((await ctrl.List()).Result);
        Assert.IsType<ForbidResult>((await ctrl.GetById(log.Id)).Result);
        Assert.IsType<ForbidResult>((await ctrl.Resolve(log.Id, new ResolveSystemErrorLogRequest("Đã kiểm tra"))).Result);
    }

    [Fact]
    public async Task Admin_can_list_filter_by_traceId_errorCode_and_isResolved()
    {
        var older = SeedLog("ERR-1203-1111", "ERR_DB_DUPLICATE_TICKET", 409, isResolved: true, DateTime.UtcNow.AddMinutes(-10));
        var target = SeedLog("ERR-1203-2222", "ERR_UNHANDLED_500", 500, isResolved: false, DateTime.UtcNow);
        await _db.SaveChangesAsync();

        var ctrl = CreateController(CreateUser(isAdmin: true));

        var allResult = await ctrl.List(page: 1, pageSize: 20);
        var allOk = Assert.IsType<OkObjectResult>(allResult.Result);
        var allPaged = Assert.IsType<AdminErrorLogPagedResponse>(allOk.Value);
        Assert.Equal(2, allPaged.TotalCount);
        Assert.Equal(2, allPaged.Summary.Total);
        Assert.Equal(1, allPaged.Summary.Unresolved);
        Assert.Equal(1, allPaged.Summary.Resolved);
        Assert.Equal(target.TraceId, allPaged.Items[0].TraceId);
        Assert.Equal(older.TraceId, allPaged.Items[1].TraceId);

        var searchResult = await ctrl.List(search: "ERR-1203-2222");
        var searchOk = Assert.IsType<OkObjectResult>(searchResult.Result);
        var searchPaged = Assert.IsType<AdminErrorLogPagedResponse>(searchOk.Value);
        var item = Assert.Single(searchPaged.Items);
        Assert.Equal(target.Id, item.Id);
        Assert.Equal(1, searchPaged.Summary.Total);
        Assert.Equal(1, searchPaged.Summary.Unresolved);
        Assert.Equal(0, searchPaged.Summary.Resolved);

        var resolvedOnlyResult = await ctrl.List(isResolved: true);
        var resolvedOnlyOk = Assert.IsType<OkObjectResult>(resolvedOnlyResult.Result);
        var resolvedOnlyPaged = Assert.IsType<AdminErrorLogPagedResponse>(resolvedOnlyOk.Value);
        Assert.Equal(1, resolvedOnlyPaged.TotalCount);
        Assert.Equal(2, resolvedOnlyPaged.Summary.Total);
        Assert.Equal(1, resolvedOnlyPaged.Summary.Unresolved);
        Assert.Equal(1, resolvedOnlyPaged.Summary.Resolved);

        var codeResult = await ctrl.List(errorCode: "ERR_DB_DUPLICATE_TICKET", isResolved: true);
        var codeOk = Assert.IsType<OkObjectResult>(codeResult.Result);
        var codePaged = Assert.IsType<AdminErrorLogPagedResponse>(codeOk.Value);
        var codeItem = Assert.Single(codePaged.Items);
        Assert.Equal(older.Id, codeItem.Id);
    }

    [Fact]
    public async Task Admin_can_resolve_using_ResolutionNote_field()
    {
        var log = SeedLog("ERR-1203-8888", "ERR_UNHANDLED_500", 500, isResolved: false);
        await _db.SaveChangesAsync();

        var ctrl = CreateController(CreateUser(isAdmin: true, name: "Quản trị viên ERP"));
        var resolveRes = await ctrl.Resolve(
            log.Id,
            new ResolveSystemErrorLogRequest(ResolutionNote: "Đã xử lý qua ResolutionNote"));
        var resolveOk = Assert.IsType<OkObjectResult>(resolveRes.Result);
        var resolved = Assert.IsType<SystemErrorLogDetailDto>(resolveOk.Value);

        Assert.True(resolved.IsResolved);
        Assert.Equal("Đã xử lý qua ResolutionNote", resolved.ResolutionNote);
    }

    [Fact]
    public async Task Admin_can_view_detail_and_resolve_error_log()
    {
        var log = SeedLog("ERR-1203-9999", "ERR_DB_FOREIGN_KEY", 400, isResolved: false);
        log.ConstraintName = "FK_warehouse_transaction_items_materials_MaterialCode";
        log.TechnicalDetail = "23503: FK violation";
        log.StackTrace = "at WarehouseService.Save()";
        await _db.SaveChangesAsync();

        var ctrl = CreateController(CreateUser(isAdmin: true, name: "Quản trị viên ERP"));

        var detailRes = await ctrl.GetById(log.Id);
        var detailOk = Assert.IsType<OkObjectResult>(detailRes.Result);
        var detail = Assert.IsType<SystemErrorLogDetailDto>(detailOk.Value);
        Assert.Equal("FK_warehouse_transaction_items_materials_MaterialCode", detail.ConstraintName);
        Assert.Equal("23503: FK violation", detail.TechnicalDetail);
        Assert.Equal("at WarehouseService.Save()", detail.StackTrace);
        Assert.False(detail.IsResolved);

        var resolveRes = await ctrl.Resolve(log.Id, new ResolveSystemErrorLogRequest("Đã đồng bộ lại danh mục vật tư."));
        var resolveOk = Assert.IsType<OkObjectResult>(resolveRes.Result);
        var resolved = Assert.IsType<SystemErrorLogDetailDto>(resolveOk.Value);
        Assert.True(resolved.IsResolved);
        Assert.NotNull(resolved.ResolvedAt);
        Assert.Equal("Quản trị viên ERP", resolved.ResolvedByName);
        Assert.Equal("Đã đồng bộ lại danh mục vật tư.", resolved.ResolutionNote);

        var persisted = await _db.SystemErrorLogs.FindAsync(log.Id);
        Assert.NotNull(persisted);
        Assert.True(persisted!.IsResolved);
        Assert.Equal("Quản trị viên ERP", persisted.ResolvedByName);
        Assert.Equal("Đã đồng bộ lại danh mục vật tư.", persisted.ResolutionNote);
    }

    [Fact]
    public async Task Admin_receives_NotFound_for_missing_log_id()
    {
        var ctrl = CreateController(CreateUser(isAdmin: true));
        var missingId = Guid.NewGuid();

        Assert.IsType<NotFoundResult>((await ctrl.GetById(missingId)).Result);
        Assert.IsType<NotFoundResult>((await ctrl.Resolve(missingId, null)).Result);
    }

    private AdminErrorLogsController CreateController(TestCurrentUser user)
    {
        var ctrl = new AdminErrorLogsController(_db, user)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        return ctrl;
    }

    private SystemErrorLog SeedLog(
        string traceId,
        string errorCode,
        int statusCode,
        bool isResolved,
        DateTime? createdAt = null)
    {
        var entity = new SystemErrorLog
        {
            TraceId = traceId,
            ErrorCode = errorCode,
            StatusCode = statusCode,
            Title = "Lỗi kiểm thử",
            UserMessage = "Thông báo thân thiện cho người dùng",
            TechnicalDetail = "Chi tiết kỹ thuật",
            HttpMethod = "POST",
            RequestPath = "/api/wms/imports",
            UserId = Guid.NewGuid(),
            UserName = "Nguyễn Văn B",
            UserEmail = "b@namviet.vn",
            IsResolved = isResolved,
            ResolvedAt = isResolved ? DateTime.UtcNow : null,
            ResolvedByName = isResolved ? "Admin" : null,
            CreatedAt = createdAt ?? DateTime.UtcNow,
        };
        _db.SystemErrorLogs.Add(entity);
        return entity;
    }

    private static TestCurrentUser CreateUser(bool isAdmin, string name = "Test User") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Email = isAdmin ? "admin@namviet.vn" : "staff@namviet.vn",
        Roles = isAdmin ? [RolePermissionTemplates.AdminRole] : ["WarehouseKeeper"],
    };

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid Id { get; set; }
        public string Email { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string EmployeeCode => "EMP-001";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles { get; set; } = [];
        public IReadOnlyList<string> Permissions { get; } = [];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => Roles.Contains(role);
        public bool HasPermission(string permission) => false;
    }
}
