namespace NamViet.ERP.Modules.Identity.Domain.Entities;

/// <summary>
/// Nhật ký lỗi hệ thống (tầng chẩn đoán 3 lớp) lưu trong schema identity để Admin tra cứu theo TraceId.
/// </summary>
public class SystemErrorLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TraceId { get; set; } = string.Empty;
    public string ErrorCode { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public string Title { get; set; } = string.Empty;
    public string UserMessage { get; set; } = string.Empty;
    public string TechnicalDetail { get; set; } = string.Empty;
    public string? ConstraintName { get; set; }
    public string HttpMethod { get; set; } = string.Empty;
    public string RequestPath { get; set; } = string.Empty;
    public Guid? UserId { get; set; }
    public string? UserName { get; set; }
    public string? UserEmail { get; set; }
    public string? StackTrace { get; set; }
    public bool IsResolved { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? ResolvedByName { get; set; }
    public string? ResolutionNote { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
