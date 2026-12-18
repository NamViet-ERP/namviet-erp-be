namespace NamViet.ERP.Api.Application.Dtos.Wms;

public record WmsNotificationItemDto(
    string Id,
    string Kind,
    string VoucherCode,
    string Title,
    string Message,
    string Route,
    string TimeLabel,
    string? ContextLabel,
    string? CreatedByName);

public record WmsPendingNotificationsDto(
    int TotalCount,
    int ImportCount,
    int ExportCount,
    int TransferCount,
    int StocktakeCount,
    IReadOnlyList<WmsNotificationItemDto> Items,
    int EstimateCount = 0,
    int PlanCount = 0,
    int OrderCount = 0,
    int PaymentCount = 0,
    int WarrantyExpiringCount = 0,
    int ArrivalOverdueCount = 0,
    int ArrivalDueCount = 0,
    int PoShortageCount = 0,
    int PoDefectCount = 0,
    int PoCommentCount = 0);

public record WmsNotificationHistoryDto(
    IReadOnlyList<WmsNotificationItemDto> Items);
