using Microsoft.AspNetCore.SignalR;
using NamViet.ERP.Api.Hubs;
using NamViet.ERP.Api.Infrastructure.Realtime;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Middleware;

/// <summary>
/// Broadcasts committed entity changes over SignalR after a successful 2xx HTTP response.
/// </summary>
public sealed class RealtimeBroadcastMiddleware(
    RequestDelegate next,
    ILogger<RealtimeBroadcastMiddleware> logger)
{
    public async Task InvokeAsync(
        HttpContext context,
        IRealtimeChangeBuffer buffer,
        ICurrentUser currentUser,
        IHubContext<ActivityHub> hub)
    {
        await next(context);

        var changes = buffer.DrainCommitted();
        if (IsReadOnlyMethod(context.Request.Method)
            || IsExcludedAuthPath(context.Request.Path)
            || context.Response.StatusCode is < 200 or >= 300
            || changes.Count == 0)
        {
            return;
        }

        var payload = new DataChangedBatchDto(
            DateTime.UtcNow,
            currentUser.IsAuthenticated ? currentUser.Id : null,
            currentUser.IsAuthenticated && !string.IsNullOrWhiteSpace(currentUser.Name)
                ? currentUser.Name
                : "Hệ thống",
            changes);

        try
        {
            await hub.Clients.All.SendAsync(ActivityHub.DataChanged, payload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to broadcast realtime data.changed batch ({ChangeCount} changes) for {Method} {Path}",
                changes.Count,
                context.Request.Method,
                context.Request.Path);
        }
    }

    private static bool IsReadOnlyMethod(string method) =>
        HttpMethods.IsGet(method)
        || HttpMethods.IsHead(method)
        || HttpMethods.IsOptions(method)
        || HttpMethods.IsTrace(method);

    private static bool IsExcludedAuthPath(PathString path) =>
        path.StartsWithSegments("/api/auth/login", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/auth/refresh", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/auth/logout", StringComparison.OrdinalIgnoreCase);
}
