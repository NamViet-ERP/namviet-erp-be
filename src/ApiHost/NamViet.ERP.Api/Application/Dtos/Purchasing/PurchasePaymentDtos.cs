namespace NamViet.ERP.Api.Application.Dtos.Purchasing;

public record PurchasePaymentVatLineDto(
    int PoItemId,
    string MaterialName,
    decimal PreVatAmount,
    decimal? VatRate,
    decimal VatAmount);

public record CreatePurchasePaymentVatLineRequest(
    int PoItemId,
    decimal? VatRate,
    decimal? VatAmount = null);

public record PurchasePaymentDto(
    string Code,
    string PoCode,
    int StageNumber,
    int? SupplierId,
    string? SupplierName,
    string? InvoiceNo,
    decimal Amount,
    DateOnly DueDate,
    string Status,
    string? Note,
    DateTime CreatedAt,
    string? CreatedByName,
    DateTime? PaidAt,
    string? PaidByName,
    decimal PreVatAmount = 0m,
    decimal? VatPercent = null,
    decimal VatAmount = 0m,
    string VatScope = "stage",
    IReadOnlyList<PurchasePaymentVatLineDto>? VatLines = null,
    decimal? VatBasePercent = null);

public record PurchasePaymentPagedResponse(
    IReadOnlyList<PurchasePaymentDto> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages);

public record CreatePurchasePaymentRequest(
    string PoCode,
    string? InvoiceNo,
    decimal? Amount,
    DateOnly DueDate,
    string? Note,
    decimal? VatPercent = null,
    decimal? VatAmount = null,
    string? VatScope = null,
    IReadOnlyList<CreatePurchasePaymentVatLineRequest>? VatLines = null,
    decimal? VatBasePercent = null);
