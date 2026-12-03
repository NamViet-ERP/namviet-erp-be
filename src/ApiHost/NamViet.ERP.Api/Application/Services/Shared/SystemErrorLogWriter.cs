using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;

namespace NamViet.ERP.Api.Application.Services.Shared;

public record SystemErrorLogWriteRequest(
    string TraceId,
    string ErrorCode,
    int StatusCode,
    string Title,
    string UserMessage,
    string TechnicalDetail,
    string? ConstraintName,
    string HttpMethod,
    string RequestPath,
    Guid? UserId,
    string? UserName,
    string? UserEmail,
    string? StackTrace);

public interface ISystemErrorLogWriter
{
    Task WriteAsync(SystemErrorLogWriteRequest request, CancellationToken ct = default);
}

/// <summary>
/// Persists high-signal system/database errors into identity.system_error_logs in an isolated DI scope.
/// Never throws so logging failures cannot mask or break HTTP error responses.
/// </summary>
public sealed class SystemErrorLogWriter(
    IServiceScopeFactory scopeFactory,
    ILogger<SystemErrorLogWriter> logger) : ISystemErrorLogWriter
{
    private const int MaxStackTraceLength = 8000;

    public async Task WriteAsync(SystemErrorLogWriteRequest request, CancellationToken ct = default)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetService<IdentityDbContext>();
            if (db is null || !db.Database.IsRelational())
                return;

            var entity = new SystemErrorLog
            {
                TraceId = TruncateRequired(request.TraceId, 40),
                ErrorCode = TruncateRequired(request.ErrorCode, 100),
                StatusCode = request.StatusCode,
                Title = TruncateRequired(request.Title, 200),
                UserMessage = TruncateRequired(request.UserMessage, 1000),
                TechnicalDetail = TruncateRequired(request.TechnicalDetail, 4000),
                ConstraintName = TruncateOptional(request.ConstraintName, 200),
                HttpMethod = TruncateRequired(request.HttpMethod, 16),
                RequestPath = TruncateRequired(request.RequestPath, 500),
                UserId = request.UserId,
                UserName = TruncateOptional(request.UserName, 200),
                UserEmail = TruncateOptional(request.UserEmail, 200),
                StackTrace = TruncateOptional(request.StackTrace, MaxStackTraceLength),
                IsResolved = false,
                CreatedAt = DateTime.UtcNow,
            };

            db.SystemErrorLogs.Add(entity);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist SystemErrorLog {TraceId}", request.TraceId);
        }
    }

    private static string TruncateRequired(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string? TruncateOptional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
