using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace NamViet.ERP.Api.Infrastructure.Authorization;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class AdminMaintenanceClearGateAttribute : ActionFilterAttribute
{
    public const string DisabledMessage =
        "Chức năng dọn dữ liệu đang bị tắt trên môi trường này (AdminMaintenance:EnableClearAll = false).";

    public override async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next)
    {
        var options = context.HttpContext?.RequestServices?
            .GetService<IOptions<AdminMaintenanceOptions>>();
        if (options?.Value.EnableClearAll == false)
        {
            context.Result = new ObjectResult(DisabledMessage)
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };
            return;
        }

        await next();
    }
}
