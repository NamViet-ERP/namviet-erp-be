namespace NamViet.ERP.Api.Application.Dtos.Purchasing;

public record PurchasingKpiLineDto(string Key, string Label, int Count);

public record PurchasingKpiMetricDto(int Count, IReadOnlyList<PurchasingKpiLineDto> Lines);

public record PurchasingDashboardSummaryDto(
    PurchasingKpiMetricDto Plans,
    PurchasingKpiMetricDto Orders,
    PurchasingKpiMetricDto Imports,
    DateTime From,
    DateTime To,
    string Period,
    DateTime GeneratedAt);

public record PurchasingDashboardChartBarDto(string Key, string Label, int Count, decimal Amount);

public record PurchasingDashboardChartDto(
    IReadOnlyList<PurchasingDashboardChartBarDto> Bars,
    DateTime From,
    DateTime To,
    string Period,
    DateTime GeneratedAt);

public record PurchasingActivityItemDto(
    long Id,
    DateTime OccurredAt,
    Guid? ActorUserId,
    string ActorName,
    string Module,
    string Action,
    string? EntityType,
    string? EntityCode,
    string Message,
    string CategoryLabel);

public record PurchasingActivityPagedResponse(
    IReadOnlyList<PurchasingActivityItemDto> Items,
    long? NextCursor,
    bool HasMore);

public record PurchasingActivityActorDto(Guid UserId, string Name);

public record FactoryPurchasingSummaryDto(
    decimal TotalPoAmount,
    decimal TotalImportedValue,
    decimal TotalPaidAmount,
    decimal CurrentStockQty,
    decimal CurrentStockValue,
    decimal TotalAllocatedToProjectsValue);

public record FactoryStockItemDto(
    string MaterialCode,
    string MaterialName,
    string Unit,
    decimal ActualQty,
    decimal AvailableQty,
    decimal LatestPrice,
    decimal TotalValue);

public record FactoryProjectPlanLineDto(
    int PlanLineId,
    string PlanCode,
    int LineNo,
    string MaterialCode,
    string ProductName,
    string Unit,
    decimal PlannedQty,
    decimal OrderedQty,
    decimal FactoryIssuedQty,
    decimal RemainingOrderableQty,
    decimal FactoryAvailableQty,
    decimal FactoryLatestPrice,
    string PlanKind = "plan",
    decimal GeneralIssuedQty = 0m,
    decimal AvailableQty = 0m,
    decimal UnitPrice = 0m);

public record FactoryProjectExportRowDto(
    string ProjectCode,
    string ProjectName,
    string MaterialCode,
    string MaterialName,
    string Unit,
    string? ExportPurpose,
    string? ExportPurposeLabel,
    decimal TotalQty,
    decimal UnitPrice,
    decimal TotalValue,
    int VoucherCount);

public record FactoryProjectExportProjectSummaryDto(
    string ProjectCode,
    string ProjectName,
    decimal TotalQty,
    decimal ManufactureQty,
    decimal InstallationQty,
    decimal TotalValue,
    int VoucherCount);

public record FactoryProjectExportsReportDto(
    IReadOnlyList<FactoryProjectExportRowDto> Rows,
    IReadOnlyList<FactoryProjectExportProjectSummaryDto> Projects,
    decimal GrandTotalQty,
    decimal GrandTotalValue);
