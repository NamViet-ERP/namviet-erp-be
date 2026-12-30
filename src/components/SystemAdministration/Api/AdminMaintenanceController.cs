using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Admin;

public sealed record AdminMaintenanceStatusDto(bool EnableClearAll);

[ApiController]
[Route("api/admin/maintenance")]
[Authorize]
public class AdminMaintenanceController(
    ICurrentUser currentUser,
    IOptions<AdminMaintenanceOptions> options) : ControllerBase
{
    [HttpGet("status")]
    public ActionResult<AdminMaintenanceStatusDto> Status()
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        return Ok(new AdminMaintenanceStatusDto(options.Value.EnableClearAll));
    }
}
