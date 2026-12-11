namespace NamViet.ERP.Api.Application.Dtos.Purchasing;

public record SupplierPriceEntryDto(
    Guid Id,
    string MaterialCode,
    string MaterialName,
    int? SupplierId,
    string? SupplierName,
    string Unit,
    decimal? KgPerUnit,
    decimal UnitPrice,
    string Currency,
    bool VatIncluded,
    decimal? VatRate,
    decimal? MinQty,
    int? LeadTimeDays,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    string Status,
    string Source,
    string? Note,
    string? RejectReason,
    string? PriceDeviationReason,
    string? ImageUrl,
    Guid CreatedById,
    string CreatedByName,
    Guid? ApprovedById,
    string? ApprovedByName,
    DateTime? ApprovedAt,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public record SupplierPriceBookSummaryDto(
    int Total,
    int Active,
    int Pending,
    int Rejected,
    int Superseded,
    int Expired);

public record SupplierPriceBookListResponseDto(
    IReadOnlyList<SupplierPriceEntryDto> Items,
    SupplierPriceBookSummaryDto Summary);

public record CreateSupplierPriceEntryRequest(
    string MaterialCode,
    int? SupplierId,
    string? Unit,
    decimal? KgPerUnit,
    decimal UnitPrice,
    string? Currency = "VND",
    bool VatIncluded = false,
    decimal? VatRate = null,
    decimal? MinQty = null,
    int? LeadTimeDays = null,
    DateOnly? ValidFrom = null,
    DateOnly? ValidTo = null,
    string? Source = "Manual",
    string? Note = null,
    string? PriceDeviationReason = null,
    bool AutoApprove = false,
    string? ImageUrl = null);

public record RejectSupplierPriceEntryRequest(
    string? RejectReason);

public record UpdateSupplierPriceEntryRequest(
    int? SupplierId,
    string? Unit,
    decimal? KgPerUnit,
    decimal UnitPrice,
    string? Currency,
    decimal? MinQty,
    int? LeadTimeDays,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    string? Note,
    string? PriceDeviationReason,
    string? ImageUrl = null);

public record SupplierPriceBookSettingsDto(
    decimal DeviationThresholdPercent = 30m,
    int ExpiringSoonDays = 15,
    bool RequireDeviationReason = true,
    bool BlockExpiredOnPo = false);

public record UpdateSupplierPriceBookSettingsRequest(
    decimal DeviationThresholdPercent,
    int ExpiringSoonDays,
    bool RequireDeviationReason,
    bool BlockExpiredOnPo);

public record SupplierPriceImportPreviewRowDto(
    int RowIndex,
    string MaterialCode,
    string? MaterialName,
    int? SupplierId,
    string? SupplierCode,
    string? SupplierName,
    string Unit,
    decimal? KgPerUnit,
    decimal UnitPrice,
    string Currency,
    bool VatIncluded,
    decimal? VatRate,
    decimal? MinQty,
    int? LeadTimeDays,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    string? Note,
    bool IsValid,
    IReadOnlyList<string> Errors,
    bool HasPriceDeviationWarning,
    decimal? DeviationPct,
    string? WarningMessage,
    string? PriceDeviationReason);

public record SupplierPriceImportPreviewResponseDto(
    int TotalRows,
    int ValidRows,
    int ErrorRows,
    int WarningRows,
    IReadOnlyList<SupplierPriceImportPreviewRowDto> Rows);

public record SupplierPriceImportCommitRowRequest(
    string MaterialCode,
    int? SupplierId,
    string? Unit,
    decimal? KgPerUnit,
    decimal UnitPrice,
    string? Currency,
    bool VatIncluded,
    decimal? VatRate,
    decimal? MinQty,
    int? LeadTimeDays,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    string? Note,
    string? PriceDeviationReason,
    string? ImageUrl = null);

public record SupplierPriceImportCommitRequest(
    IReadOnlyList<SupplierPriceImportCommitRowRequest> Rows);

public record SupplierPriceImportCommitResultDto(
    int TotalRows,
    int InsertedCount,
    int SkippedCount,
    int FailedCount,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SupplierPriceEntryDto> InsertedItems);

public record LatestPurchaseSuggestionDto(
    bool Found,
    decimal? UnitPrice,
    int? SupplierId,
    string? SupplierName,
    string? Unit,
    decimal? KgPerUnit,
    DateOnly? PurchaseDate,
    string? ReferenceCode,
    string? SourceKind);
