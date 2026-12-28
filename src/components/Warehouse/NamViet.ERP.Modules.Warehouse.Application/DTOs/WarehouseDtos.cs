using NamViet.ERP.Modules.Warehouse.Domain.Enums;

namespace NamViet.ERP.Modules.Warehouse.Application.DTOs;

public record AdminClearResultDto(int TotalProcessed, int HardDeletedCount, int SoftDeletedCount, string Message);

// ── Materials ─────────────────────────────────────────────────────────────
public record MaterialDto(
    string MaterialCode, string MaterialName, int CategoryId, string? CategoryName,
    MaterialCategoryPathDto CategoryPath,
    string Unit, string? TechnicalSpec, string? GeneralTechnicalSpec, string? QualityStandard,
    decimal? CeilingPrice, string? AbcClass,
    bool IsConsumable,
    bool IsActive,
    string? Origin = null,
    string? ImageUrl = null);

public record UpsertMaterialRequest(
    string MaterialCode, string MaterialName, int CategoryId,
    string Unit, string? TechnicalSpec, string? GeneralTechnicalSpec, string? QualityStandard,
    decimal? CeilingPrice = null, string? AbcClass = null,
    bool IsConsumable = false,
    string? Origin = null,
    string? ImageUrl = null);

// ── Suppliers ─────────────────────────────────────────────────────────────
public record SupplierPrimaryContactDto(
    int Id,
    string FullName,
    string? Position,
    string? Phone,
    string? Email,
    string Role = "primary");

public record SupplierAttachmentDto(
    Guid Id,
    int SupplierId,
    string DocType,
    string DocTypeLabel,
    string FileName,
    long FileSizeBytes,
    string ContentType,
    DateTime UploadedAt,
    string? UploadedByName,
    string? DownloadUrl = null);

public sealed record AddSupplierAttachmentLinkRequest(
    string Url,
    string DocType = "other",
    string? Title = null);

public record SupplierDto(
    int Id, string SupplierCode, string SupplierName,
    string? ContactPhone,
    int MaxDebtDays,
    decimal? CreditLimit,
    string? PaymentTerms,
    string Rating,
    string ApprovalStatus,
    bool IsBlacklisted,
    string? BlacklistReason,
    DateTime? BlacklistedAt,
    string? BlacklistedByName,
    decimal PurchasedRevenue,
    IReadOnlyList<string> IndustryGroups,
    SupplierLatestEvaluationDto? LatestEvaluation,
    string? TaxCode = null,
    string? SupplierType = null,
    string? Scope = null,
    string? Website = null,
    SupplierPrimaryContactDto? PrimaryContact = null,
    IReadOnlyList<SupplierAttachmentDto>? Attachments = null,
    int ContactCount = 0,
    string? Classification = null,
    string? HeadquartersAddress = null,
    string? FactoryAddress = null,
    string? AttachmentNote = null,
    IReadOnlyList<SupplierPrimaryContactDto>? AdditionalContacts = null);

public record SupplierLatestEvaluationDto(
    string Period,
    decimal Score,
    string Grade,
    string GradeLabel,
    DateOnly EvaluatedAt);

public record UpsertSupplierAdditionalContactItem(
    string? FullName,
    string? Position,
    string? Phone,
    string? Email);

public record UpsertSupplierRequest(
    string? SupplierCode, string SupplierName,
    string? ContactPhone, int MaxDebtDays = 30, string? PaymentTerms = null,
    decimal? CreditLimit = null,
    string? TaxCode = null,
    string? SupplierType = null,
    string? Scope = null,
    string? Website = null,
    string? ContactName = null,
    string? ContactEmail = null,
    string? ContactPosition = null,
    string? PrimaryContactName = null,
    string? PrimaryContactEmail = null,
    string? PrimaryContactPosition = null,
    string? Classification = null,
    string? HeadquartersAddress = null,
    string? FactoryAddress = null,
    string? AttachmentNote = null,
    IReadOnlyList<UpsertSupplierAdditionalContactItem>? AdditionalContacts = null)
{
    public string? ResolvedContactName => !string.IsNullOrWhiteSpace(ContactName) ? ContactName.Trim() : (!string.IsNullOrWhiteSpace(PrimaryContactName) ? PrimaryContactName.Trim() : null);
    public string? ResolvedContactEmail => !string.IsNullOrWhiteSpace(ContactEmail) ? ContactEmail.Trim() : (!string.IsNullOrWhiteSpace(PrimaryContactEmail) ? PrimaryContactEmail.Trim() : null);
    public string? ResolvedContactPosition => !string.IsNullOrWhiteSpace(ContactPosition) ? ContactPosition.Trim() : (!string.IsNullOrWhiteSpace(PrimaryContactPosition) ? PrimaryContactPosition.Trim() : null);
}

public record SupplierNextCodeDto(string NextCode);

public record SupplierImportRowPreviewDto(
    string? SupplierCode,
    string SupplierName,
    string? TaxCode,
    string? ContactPhone,
    string? Website,
    string? SupplierType,
    string? Scope,
    int MaxDebtDays,
    decimal? CreditLimit,
    string? PaymentTerms,
    string? IndustryGroups,
    bool IsValid,
    string? Error,
    string? Classification = null,
    string? Rating = null,
    string? HeadquartersAddress = null,
    string? FactoryAddress = null,
    string? ContactName = null,
    string? ContactPosition = null,
    string? AttachmentNote = null);

public record SupplierImportPreviewResponseDto(
    int TotalRows,
    int ValidRows,
    int ErrorRows,
    IReadOnlyList<SupplierImportRowPreviewDto> Rows,
    IReadOnlyList<string>? AvailableSheets = null,
    string? SelectedSheet = null);

public record SupplierImportResultDto(
    int TotalRows,
    int ImportedCount,
    int FailedCount,
    IReadOnlyList<string> Errors);

// ── Projects ──────────────────────────────────────────────────────────────
public record NextProjectCodeResponse(string ProjectCode);
public record ProjectWarehouseKeeperDto(Guid UserId, string DisplayName);
public record ProjectPersonnelDto(Guid? Id, string Name, string? EmployeeCode = null, string? Email = null);

public record ProjectDto(
    string ProjectCode, string ProjectName, string ProjectType,
    Guid PmId, string PmName, DateOnly StartDate, DateOnly? EndDate,
    decimal MaterialBudget, string Status, string? ClientName, string? ScMembers,
    decimal StockActualQty = 0,
    decimal StockPlannedQty = 0,
    decimal StockReservedQty = 0,
    int StockMaterialCount = 0,
    decimal ApprovedImportValue = 0,
    decimal MaterialBudgetRemaining = 0,
    IReadOnlyList<ProjectWarehouseKeeperDto>? WarehouseKeepers = null,
    string? Stage = null);

public record CreateProjectRequest(
    string ProjectCode, string ProjectName, ProjectType ProjectType,
    Guid PmId, string PmName, DateOnly StartDate, DateOnly? EndDate,
    decimal MaterialBudget = 0m,
    IReadOnlyList<ProjectWarehouseKeeperDto>? WarehouseKeepers = null,
    string? ClientName = null,
    string? ScMembers = null,
    string? Stage = null);

public record UpdateProjectRequest(
    string ProjectName, Guid PmId, string PmName,
    DateOnly? EndDate, decimal MaterialBudget, ProjectStatus Status,
    IReadOnlyList<ProjectWarehouseKeeperDto>? WarehouseKeepers = null,
    string? ClientName = null,
    string? ScMembers = null,
    string? Stage = null,
    DateOnly? StartDate = null,
    string? NewProjectCode = null);

public record UpdateProjectStageRequest(string? Stage);

public record UpdateProjectWarehouseConfigRequest(
    IReadOnlyList<ProjectWarehouseKeeperDto>? WarehouseKeepers = null,
    decimal? MaterialBudget = null);

// ── Project Inventory ─────────────────────────────────────────────────────
public record ProjectInventoryDto(
    string ProjectCode, string MaterialCode, string MaterialName, string Unit,
    decimal PlannedImportQty, decimal PlannedExportQty,
    decimal ActualImportQty, decimal ActualExportQty,
    decimal ActualInventoryQty, decimal PlannedInventoryQty,
    decimal ReservedQty, decimal MinStockQty,
    /// <summary>SL phiếu HL tồn kho chờ duyệt (giữ chỗ khả dụng, chưa trừ tồn thực tế).</summary>
    decimal PendingDefectQty,
    /// <summary>Đã cấp công trường qua NK / xuất thẳng gắn PO (quyết toán Đã nhận).</summary>
    decimal IssuedFromPoQty = 0,
    /// <summary>Đã cấp công trường bằng xuất thẳng lấy từ kho trung tâm.</summary>
    decimal IssuedFromGeneralQty = 0,
    /// <summary>SL dự toán đã duyệt của dự án theo version hiện hành.</summary>
    decimal EstimatedQty = 0m,
    /// <summary>SL KHMH đã duyệt/hiệu lực của dự án.</summary>
    decimal PlannedPurchaseQty = 0m,
    /// <summary>SL chưa nhập = max(0, EstimatedQty - ActualImportQty) khi EstimatedQty > 0, ngược lại 0.</summary>
    decimal RemainingToImportQty = 0m);

public record UpdateProjectInventoryMinStockRequest(decimal MinStockQty);

public record ProjectConstructionTaskDto(
    Guid Id,
    string ProjectCode,
    string ProjectName,
    string Name,
    DateOnly PlannedStart,
    DateOnly PlannedEnd,
    DateOnly? ActualEnd,
    int PercentComplete,
    int SortOrder,
    string Status,
    string? WbsCode = null,
    int Level = 0,
    Guid? ParentId = null,
    bool IsGroup = false,
    string? Department = null,
    string? StatusLabel = null,
    string? StatusTone = null,
    string? Notes = null);

public record CreateProjectConstructionTaskRequest(
    string Name,
    DateOnly PlannedStart,
    DateOnly PlannedEnd,
    DateOnly? ActualEnd,
    int PercentComplete = 0,
    string? WbsCode = null,
    int Level = 0,
    Guid? ParentId = null,
    bool IsGroup = false,
    string? Department = null,
    string? StatusLabel = null,
    string? StatusTone = null,
    string? Notes = null);

public record UpdateProjectConstructionTaskRequest(
    string Name,
    DateOnly PlannedStart,
    DateOnly PlannedEnd,
    DateOnly? ActualEnd,
    int PercentComplete,
    int SortOrder,
    string? WbsCode = null,
    int Level = 0,
    Guid? ParentId = null,
    bool IsGroup = false,
    string? Department = null,
    string? StatusLabel = null,
    string? StatusTone = null,
    string? Notes = null);

public record SyncWbsTaskItem(
    Guid? Id,
    string Name,
    DateOnly PlannedStart,
    DateOnly PlannedEnd,
    int PercentComplete,
    int SortOrder,
    string? WbsCode = null,
    int Level = 0,
    Guid? ParentId = null,
    bool IsGroup = false,
    string? Department = null,
    string? StatusLabel = null,
    string? StatusTone = null,
    string? Notes = null);

public record SyncProjectConstructionTasksRequest(
    List<SyncWbsTaskItem> Tasks);

public record ProjectPurchasingProgressLineDto(
    int Id,
    string Name,
    string Sku,
    DateOnly PlannedStart,
    DateOnly PlannedEnd,
    DateOnly? ActualEnd,
    decimal Ordered,
    decimal Received,
    int PercentComplete,
    string Status);

public record ProjectPurchasingProgressReceiptLineDto(
    string Name,
    string Sku,
    decimal Quantity);

public record ProjectPurchasingProgressReceiptDto(
    string TicketCode,
    string Status,
    DateOnly Date,
    decimal Quantity,
    IReadOnlyList<ProjectPurchasingProgressReceiptLineDto> Lines);

public record ProjectPurchasingProgressOrderDto(
    string PoCode,
    string? SupplierName,
    string PlanCode,
    DateOnly PlannedStart,
    DateOnly PlannedEnd,
    DateOnly? ActualEnd,
    decimal Ordered,
    decimal Received,
    int PercentComplete,
    string DeliveryStatus,
    string Status,
    IReadOnlyList<ProjectPurchasingProgressLineDto> Lines,
    IReadOnlyList<ProjectPurchasingProgressReceiptDto> Receipts);

public record ProjectPurchasingProgressPlanDto(
    string PlanCode,
    string Kind,
    string PlanStatus,
    DateOnly PlannedStart,
    DateOnly PlannedEnd,
    DateOnly? ActualEnd,
    decimal Ordered,
    decimal Received,
    int PercentComplete,
    string Status,
    IReadOnlyList<ProjectPurchasingProgressOrderDto> Orders);

public record ProjectPurchasingProgressDto(
    string ProjectCode,
    string ProjectName,
    DateOnly? PlannedStart,
    DateOnly? PlannedEnd,
    DateOnly? ActualEnd,
    int PercentComplete,
    string Status,
    IReadOnlyList<ProjectPurchasingProgressPlanDto> Plans,
    IReadOnlyList<ProjectPurchasingProgressOrderDto> Orders);

public record ProjectLedgerEntryDto(
    string Id,
    string Kind,
    string VoucherCode,
    string Date,
    string Status,
    decimal ItemQty,
    decimal? TotalValue);

public record MaterialCategoryDto(
    int Id, string Code, string Name, int Level, int? ParentId, int SortOrder, bool IsActive);

public record UpsertMaterialCategoryRequest(
    string Code, string Name, int Level, int? ParentId, int SortOrder = 0, bool IsActive = true);

public record MaterialUnitDto(
    int Id, string Name, int SortOrder, bool IsActive);

public record UpsertMaterialUnitRequest(
    string Name, int SortOrder = 0, bool IsActive = true);

public record MaterialOriginDto(
    int Id, string Name, string? Region, int SortOrder, bool IsActive);

public record UpsertMaterialOriginRequest(
    string Name, string? Region = null, int SortOrder = 0, bool IsActive = true)
{
    public UpsertMaterialOriginRequest(string name, int sortOrder, bool isActive)
        : this(name, null, sortOrder, isActive) { }
}

public record MaterialRegionDto(
    int Id, string Name, string? Description, int SortOrder, bool IsActive);

public record UpsertMaterialRegionRequest(
    string Name, string? Description = null, int SortOrder = 0, bool IsActive = true);

public record MaterialBrandDto(
    int Id, string Name, string? Country, string? Description, int SortOrder, bool IsActive);

public record UpsertMaterialBrandRequest(
    string Name, string? Country = null, string? Description = null, int SortOrder = 0, bool IsActive = true);

// ── Transactions ──────────────────────────────────────────────────────────
public record TransactionItemRequest(
    string MaterialCode, decimal Quantity, decimal UnitPrice,
    string? ConstructionPhase, string? Notes);

public record CreateTransactionRequest(
    TransactionType TransactionType,
    string? ProjectCode,
    int? SupplierId,
    string? InvoiceNumber,
    string? DnttNumber,
    string? Notes,
    List<TransactionItemRequest> Items);

public record TransactionDto(
    string TicketCode, string TransactionType, string? ProjectCode,
    int? SupplierId, string? SupplierName,
    string? InvoiceNumber, string? DnttNumber,
    string CreatedByName, string ApprovalStatus,
    string? ApprovedByName, DateTime? ApprovedAt,
    string? Notes, DateTime CreatedAt,
    List<TransactionItemDto> Items);

public record TransactionItemDto(
    int Id, string MaterialCode, string MaterialName,
    decimal Quantity, string Unit, decimal UnitPrice, decimal TotalAmount,
    string? ConstructionPhase, string? Notes);

public record ApproveTransactionRequest(bool Approve, string? Reason = null);

// ── Loans ─────────────────────────────────────────────────────────────────
public record LoanDto(
    string LoanCode, string BorrowingProjectCode, string LendingProjectCode,
    string MaterialCode, string MaterialName, decimal LoanQty,
    DateTime LoanDate, DateOnly? DueDate, string Status,
    string? LoanReason, string? ReturnTicketLink);

public record CreateLoanRequest(
    string BorrowingProjectCode, string LendingProjectCode,
    string MaterialCode, decimal LoanQty,
    DateOnly? DueDate, string? LoanReason);
