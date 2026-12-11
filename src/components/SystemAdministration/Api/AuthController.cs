using System.Security.Claims;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Auth;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Admin;
using NamViet.ERP.Api.Application.Services.Hr;
using NamViet.ERP.Api.Infrastructure.Auth;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Infrastructure.RateLimiting;
using NamViet.ERP.Modules.Hr.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Application.Abstractions;
using NamViet.ERP.Modules.Identity.Application.Commands;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Handlers;
using NamViet.ERP.SharedKernel.Interfaces;
using RegisterRequest = NamViet.ERP.Modules.Identity.Application.DTOs.RegisterRequest;

namespace NamViet.ERP.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController(
    IMediator mediator,
    UserManager<ApplicationUser> userManager,
    RoleManager<ApplicationRole> roleManager,
    IPermissionService permissionService,
    IEmployeeInfoProvider employeeInfo,
    IEmployeeAccountLinkSynchronizer accountLinks,
    IAuthCookieService authCookies,
    HrDbContext hrDb) : ControllerBase
{
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct) =>
        LoginWithUsernameAsync(request, ct);

    private async Task<IActionResult> LoginWithUsernameAsync(LoginRequest request, CancellationToken ct)
    {
        var auth = await mediator.Send(
            new LoginCommand(request.Username, request.Password, request.RememberMe),
            ct);
        var user = await userManager.FindByIdAsync(auth.User.Id.ToString())
            ?? throw new UnauthorizedAccessException(LoginHandler.InvalidLoginMessage);

        authCookies.SetRefreshCookie(Response, auth.RefreshToken, auth.RefreshTokenExpiry);

        var authUser = await BuildAuthUserDtoAsync(user, ct);
        return Ok(new LoginResponse(authUser, auth.AccessToken));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> Refresh([FromBody] RefreshTokenRequest? request, CancellationToken ct)
    {
        try
        {
            var refreshToken = FirstNonEmpty(request?.RefreshToken, authCookies.GetRefreshToken(Request));
            if (string.IsNullOrWhiteSpace(refreshToken))
                return Unauthorized("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");

            var auth = await mediator.Send(new RefreshTokenCommand(refreshToken), ct);
            authCookies.SetRefreshCookie(Response, auth.RefreshToken, auth.RefreshTokenExpiry);
            var user = await userManager.FindByIdAsync(auth.User.Id.ToString());
            var authUser = user is not null ? await BuildAuthUserDtoAsync(user, ct) : null;
            return Ok(new TokenPairResponse(auth.AccessToken, authUser));
        }
        catch (UnauthorizedAccessException ex)
        {
            authCookies.ClearAuthCookies(Response);
            return Unauthorized(ex.Message);
        }
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> Logout([FromBody] RefreshTokenRequest? request, CancellationToken ct)
    {
        var refreshToken = FirstNonEmpty(request?.RefreshToken, authCookies.GetRefreshToken(Request));
        await mediator.Send(new LogoutCommand(refreshToken), ct);
        authCookies.ClearAuthCookies(Response);
        return NoContent();
    }

    [HttpPost("register")]
    [RequirePermission("admin.users.create")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(
            new RegisterCommand(request.EmployeeCode, request.Name, request.Email,
                request.Password, request.Department, request.Role), ct);
        await accountLinks.AttachByCodeAsync(result.EmployeeCode, result.Id, ct);
        return CreatedAtAction(nameof(Register), result);
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var userId = User.FindFirst("sub")?.Value
            ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        if (!Guid.TryParse(userId, out var guid))
            return Unauthorized();

        var appUser = await userManager.Users.FirstOrDefaultAsync(u => u.Id == guid, ct);
        if (appUser is null)
            return Unauthorized();

        return Ok(await BuildAuthUserDtoAsync(appUser, ct));
    }

    [HttpPost("change-password")]
    [Authorize]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.CurrentPassword) || string.IsNullOrWhiteSpace(request.NewPassword))
            return BadRequest("Vui lòng nhập đầy đủ mật khẩu hiện tại và mật khẩu mới.");

        var userId = User.FindFirst("sub")?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (!Guid.TryParse(userId, out var guid))
            return Unauthorized();

        var appUser = await userManager.Users
            .FirstOrDefaultAsync(u => u.Id == guid && u.DeletedAt == null, ct);
        if (appUser is null || !appUser.IsActive)
            return Unauthorized();

        var result = await userManager.ChangePasswordAsync(appUser, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            return BadRequest(new
            {
                errors = result.Errors.Select(e => e.Description),
                message = result.Errors.FirstOrDefault()?.Description ?? "Không thể đổi mật khẩu.",
            });
        }

        appUser.UpdatedAt = DateTime.UtcNow;
        await userManager.UpdateAsync(appUser);
        return NoContent();
    }

    private async Task<AuthUserDto> BuildAuthUserDtoAsync(ApplicationUser user, CancellationToken ct)
    {
        var roles = await userManager.GetRolesAsync(user);
        var identityRole = roles.FirstOrDefault() ?? "Employee";
        var clientRole = WmsMapper.ToClientRole(identityRole);
        var linked = await employeeInfo.GetByUserAsync(user.Id, user.EmployeeCode, ct);
        var initials = string.Concat(user.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(2).Select(w => w[0])).ToUpper();
        var permissions = await permissionService.GetPermissionsForUserAsync(user, ct);

        int? departmentId = user.DepartmentId ?? linked?.DepartmentId;
        string? department = null;
        if (user.DepartmentId is int userDeptId)
        {
            department = await hrDb.Departments
                .AsNoTracking()
                .Where(d => d.Id == userDeptId && d.DeletedAt == null)
                .Select(d => d.Name)
                .FirstOrDefaultAsync(ct);
        }

        department ??= linked?.DepartmentName;

        var roleEntity = await roleManager.FindByNameAsync(identityRole);
        var roleLabel = AdminRoleNaming.DisplayLabel(roleEntity?.Description, identityRole);

        return new AuthUserDto(
            user.Id.ToString(),
            user.UserName ?? user.Email ?? "",
            clientRole,
            user.Name,
            initials,
            roleLabel,
            user.Email ?? "",
            linked?.EmployeeId.ToString(),
            linked?.ClientStatus,
            permissions,
            department,
            departmentId);
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
