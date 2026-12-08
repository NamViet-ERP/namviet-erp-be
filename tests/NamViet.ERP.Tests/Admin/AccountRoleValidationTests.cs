using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NamViet.ERP.Api.Application.Dtos.Admin;
using NamViet.ERP.Api.Application.Services.Admin;
using NamViet.ERP.Api.Application.Services.Hr;
using NamViet.ERP.Api.Controllers.Admin;
using NamViet.ERP.Modules.Hr.Domain.Entities;
using NamViet.ERP.Modules.Hr.Infrastructure.Persistence;
using NamViet.ERP.Modules.Hr.Infrastructure.Services;
using NamViet.ERP.Modules.Identity.Application.Abstractions;
using NamViet.ERP.Modules.Identity.Application.Commands;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Handlers;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Admin;

public sealed class AccountRoleValidationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateSystem_missing_requested_role_does_not_create_or_downgrade_account(bool hasLegacyEmployeeRole)
    {
        await using var provider = CreateServices();
        await using var scope = provider.CreateAsyncScope();
        await AddRolesAsync(scope.ServiceProvider, hasLegacyEmployeeRole ? ["Employee"] : []);

        var result = await scope.ServiceProvider.GetRequiredService<AdminUsersController>()
            .CreateSystem(SystemRequest("hr"), default);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Users.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provision_missing_requested_role_leaves_employee_unlinked_and_creates_no_account(bool hasLegacyEmployeeRole)
    {
        await using var provider = CreateServices();
        await using var scope = provider.CreateAsyncScope();
        await AddRolesAsync(scope.ServiceProvider, hasLegacyEmployeeRole ? ["Employee"] : []);
        var employee = await AddEmployeeAsync(scope.ServiceProvider);

        var result = await scope.ServiceProvider.GetRequiredService<AdminUsersController>()
            .Provision(new(employee.Id.ToString(), "hr", "Test-only-password123!"), default);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        var hr = scope.ServiceProvider.GetRequiredService<HrDbContext>();
        hr.ChangeTracker.Clear();
        Assert.Null((await hr.Employees.SingleAsync()).UserId);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Users.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Register_missing_requested_role_does_not_create_or_downgrade_account(bool hasLegacyEmployeeRole)
    {
        await using var provider = CreateServices();
        await using var scope = provider.CreateAsyncScope();
        await AddRolesAsync(scope.ServiceProvider, hasLegacyEmployeeRole ? ["Employee"] : []);

        await Assert.ThrowsAsync<DomainRuleException>(() => scope.ServiceProvider.GetRequiredService<RegisterHandler>()
            .Handle(new("SYS-TEST", "Test account", "register@example.test", "Test-only-password123!", null, "HR"), default));

        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Users.ToListAsync());
    }

    [Fact]
    public async Task Existing_requested_role_is_assigned_by_all_creation_paths()
    {
        await using var provider = CreateServices();
        await using var scope = provider.CreateAsyncScope();
        await AddRolesAsync(scope.ServiceProvider, ["HR"]);
        var controller = scope.ServiceProvider.GetRequiredService<AdminUsersController>();
        var employee = await AddEmployeeAsync(scope.ServiceProvider);

        Assert.IsType<OkObjectResult>((await controller.CreateSystem(SystemRequest("hr"), default)).Result);
        Assert.IsType<OkObjectResult>((await controller.Provision(new(employee.Id.ToString(), "hr", "Test-only-password123!"), default)).Result);
        await scope.ServiceProvider.GetRequiredService<RegisterHandler>().Handle(
            new("SYS-REGISTER", "Registered account", "register@example.test", "Test-only-password123!", null, "HR"), default);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var users = await userManager.Users.ToListAsync();
        Assert.Equal(3, users.Count);
        foreach (var user in users)
            Assert.Equal(["HR"], await userManager.GetRolesAsync(user));
        Assert.NotNull(employee.UserId);
    }

    [Fact]
    public async Task Admin_reset_password_clears_lockout_immediately()
    {
        await using var provider = CreateLockoutServices();
        await using var scope = provider.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var loginHandler = scope.ServiceProvider.GetRequiredService<LoginHandler>();
        var controller = scope.ServiceProvider.GetRequiredService<AdminUsersController>();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "locked.reset@namvietts.com",
            Email = "locked.reset@namvietts.com",
            EmployeeCode = "SYS-LOCK1",
            Name = "Locked Reset User",
            IsActive = true,
            LockoutEnabled = true
        };
        Assert.True((await userManager.CreateAsync(user, "OldPassword123!")).Succeeded);

        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(
                () => loginHandler.Handle(new LoginCommand(user.Email!, "WrongPassword!"), CancellationToken.None));
        }

        Assert.True(await userManager.IsLockedOutAsync(user));

        var result = await controller.ResetPassword(
            user.Id.ToString(),
            new ResetAdminPasswordRequest("NewPassword123!"),
            CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await userManager.IsLockedOutAsync(user));
        Assert.Equal(0, await userManager.GetAccessFailedCountAsync(user));

        var auth = await loginHandler.Handle(
            new LoginCommand(user.Email!, "NewPassword123!"),
            CancellationToken.None);
        Assert.NotEmpty(auth.AccessToken);
    }

    [Fact]
    public async Task Admin_enable_status_clears_lockout_immediately()
    {
        await using var provider = CreateLockoutServices();
        await using var scope = provider.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var loginHandler = scope.ServiceProvider.GetRequiredService<LoginHandler>();
        var controller = scope.ServiceProvider.GetRequiredService<AdminUsersController>();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "locked.status@namvietts.com",
            Email = "locked.status@namvietts.com",
            EmployeeCode = "SYS-LOCK2",
            Name = "Locked Status User",
            IsActive = true,
            LockoutEnabled = true
        };
        Assert.True((await userManager.CreateAsync(user, "Password123!")).Succeeded);

        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(
                () => loginHandler.Handle(new LoginCommand(user.Email!, "WrongPassword!"), CancellationToken.None));
        }

        Assert.True(await userManager.IsLockedOutAsync(user));

        var result = await controller.SetStatus(
            user.Id.ToString(),
            "manual",
            new UpdateAdminUserStatusRequest(true),
            CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await userManager.IsLockedOutAsync(user));
        Assert.Equal(0, await userManager.GetAccessFailedCountAsync(user));

        var auth = await loginHandler.Handle(
            new LoginCommand(user.Email!, "Password123!"),
            CancellationToken.None);
        Assert.NotEmpty(auth.AccessToken);
    }

    [Fact]
    public async Task Admin_update_profile_preserves_email_casing()
    {
        await using var provider = CreateLockoutServices();
        await using var scope = provider.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var controller = scope.ServiceProvider.GetRequiredService<AdminUsersController>();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "nguyenvu@namvietts.com",
            Email = "nguyenvu@namvietts.com",
            EmployeeCode = "SYS-CASE1",
            Name = "Nguyen Vu",
            IsActive = true
        };
        Assert.True((await userManager.CreateAsync(user, "Password123!")).Succeeded);

        var result = await controller.UpdateProfile(
            user.Id.ToString(),
            "manual",
            new UpdateAdminUserProfileRequest("Nguyen Vu", "Nguyenvu@namvietts.com"),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<AdminUserDto>(ok.Value);
        Assert.Equal("Nguyenvu@namvietts.com", dto.Email);

        var reloaded = await userManager.FindByIdAsync(user.Id.ToString());
        Assert.NotNull(reloaded);
        Assert.Equal("Nguyenvu@namvietts.com", reloaded!.Email);
        Assert.Equal("Nguyenvu@namvietts.com", reloaded.UserName);
    }

    private static CreateSystemAccountRequest SystemRequest(string role) =>
        new("System test", "system@example.test", null, null, null, null, role, "Test-only-password123!");

    private static async Task AddRolesAsync(IServiceProvider services, string[] roles)
    {
        var manager = services.GetRequiredService<RoleManager<ApplicationRole>>();
        foreach (var role in roles)
            Assert.True((await manager.CreateAsync(new ApplicationRole { Name = role, IsActive = true })).Succeeded);
    }

    private static async Task<Employee> AddEmployeeAsync(IServiceProvider services)
    {
        var hr = services.GetRequiredService<HrDbContext>();
        var employee = new Employee
        {
            Code = "NV-TEST", FullName = "Employee test", Email = "employee@example.test",
            BirthDate = new DateOnly(1990, 1, 1), JoinDate = new DateOnly(2026, 1, 1),
            Gender = Gender.Other, Education = Education.Other, Status = EmployeeStatus.Active,
        };
        hr.Employees.Add(employee);
        await hr.SaveChangesAsync();
        return employee;
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString("N");
        services.AddLogging();
        services.AddDbContext<IdentityDbContext>(options => options.UseInMemoryDatabase($"identity-{database}"));
        services.AddDbContext<HrDbContext>(options => options.UseInMemoryDatabase($"hr-{database}"));
        services.AddIdentityCore<ApplicationUser>().AddRoles<ApplicationRole>().AddEntityFrameworkStores<IdentityDbContext>();
        services.AddScoped<IEmployeeUserLinkService, EmployeeUserLinkService>();
        services.AddScoped<IEmployeeAccountLinkSynchronizer, EmployeeAccountLinkSynchronizer>();
        services.AddScoped<IRefreshTokenRevoker, StubRefreshTokenRevoker>();
        services.AddScoped<IAdminUserQueryService, AdminUserQueryService>();
        services.AddScoped<AdminUsersController>();
        services.AddScoped<RegisterHandler>();
        return services.BuildServiceProvider();
    }

    private static ServiceProvider CreateLockoutServices()
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString("N");
        services.AddLogging();
        services.AddDbContext<IdentityDbContext>(options => options.UseInMemoryDatabase($"identity-lockout-{database}"));
        services.AddDbContext<HrDbContext>(options => options.UseInMemoryDatabase($"hr-lockout-{database}"));
        services
            .AddIdentity<ApplicationUser, ApplicationRole>(IdentitySecurityOptions.ConfigureLockout)
            .AddEntityFrameworkStores<IdentityDbContext>()
            .AddDefaultTokenProviders();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SigningKey"] = "test-only-signing-key-at-least-32-characters",
                ["Jwt:Issuer"] = "tests",
                ["Jwt:Audience"] = "tests"
            })
            .Build();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IRefreshTokenHasher, RefreshTokenHasher>();
        services.AddScoped<ITokenService, TokenService>();
        services.AddScoped<IPermissionService, StubPermissionService>();
        services.AddScoped<IEmployeeInfoProvider, StubEmployeeInfoProvider>();
        services.AddScoped<IEmployeeUserLinkService, EmployeeUserLinkService>();
        services.AddScoped<IEmployeeAccountLinkSynchronizer, EmployeeAccountLinkSynchronizer>();
        services.AddScoped<IRefreshTokenRevoker, StubRefreshTokenRevoker>();
        services.AddScoped<IAdminUserQueryService, AdminUserQueryService>();
        services.AddScoped<AdminUsersController>();
        services.AddScoped<LoginHandler>();
        return services.BuildServiceProvider();
    }

    private sealed class StubRefreshTokenRevoker : IRefreshTokenRevoker
    {
        public Task<int> RevokeAllForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(0);
    }

    private sealed class StubEmployeeInfoProvider : IEmployeeInfoProvider
    {
        public Task<LinkedEmployeeInfo?> GetByUserAsync(
            Guid userId,
            string? employeeCode,
            CancellationToken ct = default) =>
            Task.FromResult<LinkedEmployeeInfo?>(null);
    }

    private sealed class StubPermissionService : IPermissionService
    {
        public Task<IReadOnlyList<string>> GetPermissionsForUserAsync(
            ApplicationUser user,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> GetPermissionsForRoleAsync(
            ApplicationRole role,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task SetRolePermissionsAsync(
            ApplicationRole role,
            IReadOnlyList<string> permissions,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public IReadOnlyList<string> ValidatePermissions(IReadOnlyList<string> permissions) => permissions;
    }
}
