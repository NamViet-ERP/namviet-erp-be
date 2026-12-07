using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/warehouse/notifications")]
[Authorize]
public class WmsNotificationsController(
    IWmsNotificationService notifications,
    ICurrentUser currentUser) : ControllerBase
{
    [HttpGet("pending")]
    public async Task<ActionResult<WmsPendingNotificationsDto>> Pending(CancellationToken ct)
    {
        if (!HasAnyNotificationPermission(currentUser.Permissions))
            return Ok(new WmsPendingNotificationsDto(0, 0, 0, 0, 0, []));

        return Ok(await notifications.GetPendingAsync(currentUser.Permissions, ct));
    }

    [HttpGet("history")]
    public async Task<ActionResult<WmsNotificationHistoryDto>> History(
        [FromQuery] int limit = 30,
        CancellationToken ct = default)
    {
        if (!HasAnyNotificationPermission(currentUser.Permissions))
            return Ok(new WmsNotificationHistoryDto([]));

        return Ok(await notifications.GetHistoryAsync(currentUser.Permissions, limit, ct));
    }

    private static bool HasAnyNotificationPermission(IReadOnlyList<string> permissions) =>
        permissions.Contains("wms.imports.view:all")
        || permissions.Contains("wms.exports.view:all")
        || permissions.Contains("wms.transfers.view:all")
        || permissions.Contains("wms.stocktakes.view:all")
        || permissions.Contains("purchasing.estimates.approve_l1")
        || permissions.Contains("purchasing.estimates.approve_l2")
        || permissions.Contains("purchasing.estimates.view")
        || permissions.Contains("purchasing.plans.approve_l1")
        || permissions.Contains("purchasing.plans.approve_l2")
        || permissions.Contains("purchasing.plans.view")
        || permissions.Contains("purchasing.orders.approve_l1")
        || permissions.Contains("purchasing.orders.approve_l2")
        || permissions.Contains("purchasing.orders.view")
        || permissions.Contains("purchasing.payments.view")
        || permissions.Contains("purchasing.payments.pay")
        || permissions.Contains("purchasing.warranties.view");
}
