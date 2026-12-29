namespace NamViet.ERP.Api.Application.Dtos.Wms;

public record WmsMovementSummaryDto(
    int ImportCount,
    decimal ImportValue,
    int ExportCount,
    decimal ExportValue,
    int TransferCount);

public record WmsStockReportRowDto(
    string ProjectCode,
    string ProjectName,
    string MaterialCode,
    string MaterialName,
    string Unit,
    decimal Qty);

public record WmsPendingVoucherRowDto(
    string Kind,
    string VoucherCode,
    string Date,
    string CreatedBy,
    string? Project);

public record WmsPendingReportDto(
    int ImportCount,
    int ExportCount,
    int TransferCount,
    int StocktakeCount,
    IReadOnlyList<WmsPendingVoucherRowDto> Items);

public record WmsAccountingStockRowDto(
    string WarehouseId,
    string WarehouseName,
    string MaterialCode,
    string MaterialName,
    string Unit,
    decimal OpeningQty,
    decimal OpeningValue,
    decimal ImportQty,
    decimal ImportValue,
    decimal ExportQty,
    decimal ExportValue,
    decimal ClosingQty,
    decimal ClosingValue);

public record WmsAccountingSummaryReportDto(
    DateOnly? DateFrom,
    DateOnly? DateTo,
    IReadOnlyList<WmsAccountingStockRowDto> Rows);

public record WmsProjectXntSummaryRowDto(
    string ProjectCode,
    string ProjectName,
    string MaterialCode,
    string MaterialName,
    string Unit,
    string SourceType,
    string ImportWarehouseName,
    string ExportWarehouseName,
    decimal OpeningQty,
    decimal OpeningValue,
    decimal ImportQty,
    decimal ImportValue,
    decimal ExportQty,
    decimal ExportValue,
    decimal ClosingQty,
    decimal ClosingValue);

public record WmsProjectXntDetailRowDto(
    string ProjectCode,
    string ProjectName,
    string ApprovedDate,
    string TicketCode,
    string MaterialCode,
    string MaterialName,
    string Unit,
    string WarehouseName,
    string SourceType,
    decimal ImportQty,
    decimal ImportUnitPrice,
    decimal ImportAmount,
    decimal ExportQty,
    decimal ExportUnitPrice,
    decimal ExportAmount,
    string? SupplierName = null,
    string? InvoiceNumber = null,
    string? ExportPurpose = null,
    string? ExportPurposeLabel = null,
    string? CreatedBy = null,
    string? ApprovedBy = null);

public record WmsCompanyTotalRowDto(
    string MaterialCode,
    string MaterialName,
    string Unit,
    decimal GeneralQty,
    decimal GeneralValue,
    decimal ProjectQty,
    decimal ProjectValue,
    decimal FactoryQty,
    decimal FactoryValue,
    decimal TotalQty,
    decimal TotalValue);

public record WarehouseStockItemDto(
    string MaterialCode,
    string MaterialName,
    string Unit,
    decimal Qty);
