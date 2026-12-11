using System.Reflection;
using System.Security.Claims;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NamViet.ERP.Api.Application.Dtos.Admin;
using NamViet.ERP.Api.Application.Dtos.Auth;
using NamViet.ERP.Api.Application.Dtos.Hr;
using NamViet.ERP.Api.Application.Services.Admin;
using NamViet.ERP.Api.Application.Services.Hr;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Admin;
using NamViet.ERP.Api.Infrastructure.Auth;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Hr.Domain.Entities;
using NamViet.ERP.Modules.Hr.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Application.Abstractions;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Admin;

public sealed class UserDepartmentTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly IdentityDbContext _identityDb;
    private readonly HrDbContext _hrDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RoleManager<ApplicationRole> _roleManager;

    public UserDepartmentTests()
    {
        var dbSuffix = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddDataProtection();
        services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase($"id_{dbSuffix}"));
        services.AddDbContext<HrDbContext>(o => o.UseInMemoryDatabase($"hr_{dbSuffix}"));
        services.AddIdentityCore<ApplicationUser>(o =>
            {
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequiredLength = 6;
            })
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<IdentityDbContext>()
            .AddDefaultTokenProviders();
        services.AddScoped<IPermissionService, PermissionService>();
        services.AddScoped<IRefreshTokenRevoker, RefreshTokenRevoker>();

        _sp = services.BuildServiceProvider();
        _identityDb = _sp.GetRequiredService<IdentityDbContext>();
        _hrDb = _sp.GetRequiredService<HrDbContext>();
        _userManager = _sp.GetRequiredService<UserManager<ApplicationUser>>();
        _roleManager = _sp.GetRequiredService<RoleManager<ApplicationRole>>();
    }

    public void Dispose()
    {
        _identityDb.Database.EnsureDeleted();
        _hrDb.Database.EnsureDeleted();
        _sp.Dispose();
    }

    [Fact]
    public async Task AuthMe_resolves_department_from_user_DepartmentId_and_falls_back_to_linked_employee()
    {
        var dept = new Department { Code = "KHO", Name = "Phòng Kho vận", IsActive = true };
        _hrDb.Departments.Add(dept);
        await _hrDb.SaveChangesAsync();

        await _roleManager.CreateAsync(new ApplicationRole { Name = "Staff", Description = "Nhân viên kho", IsActive = true });

        var userWithDept = new ApplicationUser
        {
            EmployeeCode = "SYS-001",
            Name = "Nguyễn Văn An",
            Email = "an@namviet.vn",
            UserName = "an@namviet.vn",
            DepartmentId = dept.Id,
            IsActive = true,
        };
        await _userManager.CreateAsync(userWithDept, "Pass123!");
        await _userManager.AddToRoleAsync(userWithDept, "Staff");

        var userFallback = new ApplicationUser
        {
            EmployeeCode = "NV-002",
            Name = "Trần Thị Bình",
            Email = "binh@namviet.vn",
            UserName = "binh@namviet.vn",
            DepartmentId = null,
            IsActive = true,
        };
        await _userManager.CreateAsync(userFallback, "Pass123!");
        await _userManager.AddToRoleAsync(userFallback, "Staff");

        var employeeInfo = new StubEmployeeInfoProvider(new Dictionary<Guid, LinkedEmployeeInfo>
        {
            [userFallback.Id] = new LinkedEmployeeInfo(42, "Phòng Cung ứng", "Đang làm", 99),
        });

        var controller = CreateAuthController(employeeInfo, userWithDept.Id);
        var me1 = Assert.IsType<OkObjectResult>(await controller.Me(CancellationToken.None));
        var dto1 = Assert.IsType<AuthUserDto>(me1.Value);
        Assert.Equal("Phòng Kho vận", dto1.Department);
        Assert.Equal(dept.Id, dto1.DepartmentId);
        Assert.Equal("Nhân viên kho", dto1.RoleLabel);

        var controller2 = CreateAuthController(employeeInfo, userFallback.Id);
        var me2 = Assert.IsType<OkObjectResult>(await controller2.Me(CancellationToken.None));
        var dto2 = Assert.IsType<AuthUserDto>(me2.Value);
        Assert.Equal("Phòng Cung ứng", dto2.Department);
        Assert.Equal(99, dto2.DepartmentId);
    }

    [Fact]
    public async Task AuthChangePassword_validates_current_password_and_updates_password()
    {
        var user = new ApplicationUser
        {
            EmployeeCode = "SYS-010",
            Name = "Lê Văn Cường",
            Email = "cuong@namviet.vn",
            UserName = "cuong@namviet.vn",
            IsActive = true,
        };
        await _userManager.CreateAsync(user, "OldPass1!");

        var controller = CreateAuthController(new StubEmployeeInfoProvider([]), user.Id);

        var wrongResult = await controller.ChangePassword(
            new ChangePasswordRequest("WrongPass!", "NewPass1!"),
            CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(wrongResult);

        var okResult = await controller.ChangePassword(
            new ChangePasswordRequest("OldPass1!", "NewPass1!"),
            CancellationToken.None);
        Assert.IsType<NoContentResult>(okResult);

        Assert.True(await _userManager.CheckPasswordAsync(user, "NewPass1!"));
    }

    [Fact]
    public async Task AdminUsers_CreateSystem_and_SetDepartment_persist_and_resolve_DepartmentId()
    {
        var dept1 = new Department { Code = "KT", Name = "Phòng Kỹ thuật", IsActive = true };
        var dept2 = new Department { Code = "KD", Name = "Phòng Kinh doanh", IsActive = true };
        _hrDb.Departments.AddRange(dept1, dept2);
        await _hrDb.SaveChangesAsync();

        await _roleManager.CreateAsync(new ApplicationRole { Name = "Warehouse_Keeper", Description = "Thủ kho", IsActive = true });

        var sync = new StubLinkSynchronizer();
        var queryService = new AdminUserQueryService(_userManager, _identityDb, _hrDb, sync);
        var controller = new AdminUsersController(
            queryService,
            _userManager,
            _roleManager,
            _hrDb,
            _sp.GetRequiredService<IRefreshTokenRevoker>(),
            sync);

        var createResult = await controller.CreateSystem(
            new CreateSystemAccountRequest(
                "Phạm Minh Đức",
                "duc@namviet.vn",
                "0901234567",
                "SYS-100",
                null,
                null,
                "storekeeper",
                "Pass1234!",
                dept1.Id),
            CancellationToken.None);

        var okCreate = Assert.IsType<OkObjectResult>(createResult.Result);
        var createdDto = Assert.IsType<AdminUserDto>(okCreate.Value);
        Assert.Equal("Phòng Kỹ thuật", createdDto.Department);
        Assert.Equal(dept1.Id, createdDto.DepartmentId);

        var listResult = await queryService.ListAsync(new AdminUserListQuery(1, 10), CancellationToken.None);
        var listed = Assert.Single(listResult.Items);
        Assert.Equal("Phòng Kỹ thuật", listed.Department);
        Assert.Equal(dept1.Id, listed.DepartmentId);

        var badDept = await controller.SetDepartment(
            createdDto.Id,
            new UpdateAdminUserDepartmentRequest(9999),
            "manual",
            CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badDept.Result);

        var updateResult = await controller.SetDepartment(
            createdDto.Id,
            new UpdateAdminUserDepartmentRequest(dept2.Id),
            "manual",
            CancellationToken.None);
        var okUpdate = Assert.IsType<OkObjectResult>(updateResult.Result);
        var updatedDto = Assert.IsType<AdminUserDto>(okUpdate.Value);
        Assert.Equal("Phòng Kinh doanh", updatedDto.Department);
        Assert.Equal(dept2.Id, updatedDto.DepartmentId);
    }

    [Fact]
    public async Task DepartmentsController_manages_user_assignments_counts_and_delete_guard()
    {
        var dept = new Department { Code = "CSKH", Name = "Phòng CSKH", IsActive = true };
        _hrDb.Departments.Add(dept);
        await _hrDb.SaveChangesAsync();

        await _roleManager.CreateAsync(new ApplicationRole { Name = "Staff", Description = "Nhân viên", IsActive = true });

        var u1 = new ApplicationUser
        {
            EmployeeCode = "SYS-201",
            Name = "Hoàng Thị Hoa",
            Email = "hoa@namviet.vn",
            UserName = "hoa@namviet.vn",
            IsActive = true,
        };
        var u2 = new ApplicationUser
        {
            EmployeeCode = "SYS-202",
            Name = "Vũ Văn Nam",
            Email = "nam@namviet.vn",
            UserName = "nam@namviet.vn",
            DeletedAt = DateTime.UtcNow,
            DepartmentId = dept.Id,
            IsActive = false,
        };
        await _userManager.CreateAsync(u1, "Pass123!");
        await _userManager.CreateAsync(u2, "Pass123!");
        await _userManager.AddToRoleAsync(u1, "Staff");

        var controller = new DepartmentsController(_hrDb, _identityDb);

        var assignRes = await controller.AssignUsers(
            dept.Id,
            new AssignDepartmentUsersRequest([u1.Id]),
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(assignRes);

        var getAllRes = await controller.GetAll(activeOnly: true, CancellationToken.None);
        var okAll = Assert.IsType<OkObjectResult>(getAllRes.Result);
        var depts = Assert.IsAssignableFrom<IEnumerable<DepartmentDto>>(okAll.Value);
        var deptDto = Assert.Single(depts);
        Assert.Equal(1, deptDto.UserCount);

        var getUsersRes = await controller.GetUsers(dept.Id, CancellationToken.None);
        var okUsers = Assert.IsType<OkObjectResult>(getUsersRes.Result);
        var users = Assert.IsAssignableFrom<IReadOnlyList<DepartmentUserDto>>(okUsers.Value);
        var assignedUser = Assert.Single(users);
        Assert.Equal(u1.Id, assignedUser.Id);
        Assert.Equal("SYS-201", assignedUser.EmployeeCode);
        Assert.Equal("Nhân viên", assignedUser.Role);

        var deleteConflict = await controller.Delete(dept.Id, CancellationToken.None);
        Assert.IsType<ConflictObjectResult>(deleteConflict);

        var removeRes = await controller.RemoveUser(dept.Id, u1.Id, CancellationToken.None);
        Assert.IsType<NoContentResult>(removeRes);

        var deleteOk = await controller.Delete(dept.Id, CancellationToken.None);
        Assert.IsType<NoContentResult>(deleteOk);
    }

    [Fact]
    public void DepartmentsController_allows_admin_users_and_roles_permissions()
    {
        var viewMethods = new[] { nameof(DepartmentsController.GetAll), nameof(DepartmentsController.GetById), nameof(DepartmentsController.GetEmployees), nameof(DepartmentsController.GetUsers) };
        foreach (var methodName in viewMethods)
        {
            var attr = typeof(DepartmentsController).GetMethod(methodName)!.GetCustomAttribute<RequireAnyPermissionAttribute>();
            Assert.NotNull(attr);
            Assert.Contains("admin.users.view:all", attr!.Policy);
            Assert.Contains("admin.roles.view:all", attr.Policy);
        }

        var manageMethods = new[] { nameof(DepartmentsController.Create), nameof(DepartmentsController.Update), nameof(DepartmentsController.AssignEmployees), nameof(DepartmentsController.AssignUsers), nameof(DepartmentsController.RemoveUser), nameof(DepartmentsController.Delete) };
        foreach (var methodName in manageMethods)
        {
            var attr = typeof(DepartmentsController).GetMethod(methodName)!.GetCustomAttribute<RequireAnyPermissionAttribute>();
            Assert.NotNull(attr);
            Assert.Contains("admin.users.update", attr!.Policy);
            Assert.Contains("admin.roles.update", attr.Policy);
        }
    }

    private AuthController CreateAuthController(IEmployeeInfoProvider employeeInfo, Guid userId)
    {
        var controller = new AuthController(
            new NoOpMediator(),
            _userManager,
            _roleManager,
            _sp.GetRequiredService<IPermissionService>(),
            employeeInfo,
            new StubLinkSynchronizer(),
            new NoOpAuthCookieService(),
            _hrDb);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("sub", userId.ToString()),
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                ], "Test")),
            },
        };
        return controller;
    }

    private sealed class StubEmployeeInfoProvider(Dictionary<Guid, LinkedEmployeeInfo> map) : IEmployeeInfoProvider
    {
        public Task<LinkedEmployeeInfo?> GetByUserAsync(Guid userId, string? employeeCode, CancellationToken ct = default)
            => Task.FromResult(map.GetValueOrDefault(userId));
    }

    private sealed class StubLinkSynchronizer : IEmployeeAccountLinkSynchronizer
    {
        public Task<int> SynchronizeAsync(CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> AttachByCodeAsync(string employeeCode, Guid userId, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class NoOpAuthCookieService : IAuthCookieService
    {
        public void SetRefreshCookie(HttpResponse response, string refreshToken, DateTime expiresAtUtc) { }
        public string? GetRefreshToken(HttpRequest request) => null;
        public void ClearAuthCookies(HttpResponse response) { }
    }

    private sealed class NoOpMediator : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => throw new NotImplementedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification
            => Task.CompletedTask;
    }
}
