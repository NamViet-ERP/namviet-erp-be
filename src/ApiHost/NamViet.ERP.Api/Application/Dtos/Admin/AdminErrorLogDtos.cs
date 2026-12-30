namespace NamViet.ERP.Api.Application.Dtos.Admin;

public record SystemErrorLogSummaryDto(
    Guid Id,
    string TraceId,
    string ErrorCode,
    int StatusCode,
    string Title,
    string UserMessage,
    string HttpMethod,
    string RequestPath,
    Guid? UserId,
    string? UserName,
    string? UserEmail,
    bool IsResolved,
    DateTime? ResolvedAt,
    string? ResolvedByName,
    DateTime CreatedAt);

public record SystemErrorLogDetailDto(
    Guid Id,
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
    string? StackTrace,
    bool IsResolved,
    DateTime? ResolvedAt,
    string? ResolvedByName,
    string? ResolutionNote,
    DateTime CreatedAt);

public record AdminErrorLogSummaryCountsDto(
    int Total,
    int Unresolved,
    int Resolved);

public record AdminErrorLogPagedResponse(
    IReadOnlyList<SystemErrorLogSummaryDto> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages,
    AdminErrorLogSummaryCountsDto Summary);

public record ResolveSystemErrorLogRequest(
    string? Note = null,
    string? ResolutionNote = null);
