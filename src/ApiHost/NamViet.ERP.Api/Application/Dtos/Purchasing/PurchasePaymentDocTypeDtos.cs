namespace NamViet.ERP.Api.Application.Dtos.Purchasing;

public record PurchasePaymentDocTypeDto(
    int Id,
    string Code,
    string Name,
    string? Description,
    int SortOrder,
    bool IsActive,
    bool IsSystem,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public record CreatePurchasePaymentDocTypeRequest(
    string? Code,
    string Name,
    string? Description = null,
    int? SortOrder = null,
    bool IsActive = true);

public record UpdatePurchasePaymentDocTypeRequest(
    string Name,
    string? Description = null,
    int? SortOrder = null,
    bool IsActive = true);
