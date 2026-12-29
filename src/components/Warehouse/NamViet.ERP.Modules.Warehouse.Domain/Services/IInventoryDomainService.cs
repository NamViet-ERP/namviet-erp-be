using NamViet.ERP.Modules.Warehouse.Domain.Entities;

namespace NamViet.ERP.Modules.Warehouse.Domain.Services;

public record ReservationResult(decimal ReservedFromStock, decimal Shortfall);

/// <summary>Phiếu HL nguồn tồn kho, trạng thái chờ duyệt - giữ chỗ khả dụng kho dự án.</summary>
public readonly record struct PendingStockDefectHold(string ProjectCode, string MaterialCode, decimal Quantity);

/// <summary>Giá nhập gần nhất giữ nguyên cặp (Đơn giá theo kg/đvt gốc, Kg/ĐVT).</summary>
public readonly record struct LatestImportPricing(decimal UnitPrice, decimal? KgPerUnit);

public interface IInventoryDomainService
{
    /// <summary>
    /// Tồn khả dụng kho dự án = tồn thực tế − xuất/chuyển dự kiến − phiếu HL tồn kho chờ duyệt.
    /// </summary>
    Task<decimal> GetProjectAvailableQtyAsync(
        string projectCode,
        string materialCode,
        string? excludeStockDefectTicketCode = null,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, decimal>> GetPendingStockDefectQtyByMaterialAsync(
        string projectCode,
        string? excludeStockDefectTicketCode = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<PendingStockDefectHold>> ListPendingStockDefectHoldsAsync(
        CancellationToken ct = default);

    Task<ReservationResult> CreateReservationAsync(
        string warehouseId,
        string projectCode,
        string materialCode,
        decimal requestedQty,
        string sourceTicketCode,
        CancellationToken ct = default);

    Task FulfillReservationsAsync(string sourceTicketCode, CancellationToken ct = default);
    Task CancelReservationsAsync(string sourceTicketCode, CancellationToken ct = default);

    /// <summary>Ghi dự kiến nhập vào tồn dự án (phiếu nháp/chờ duyệt) — không giữ kho tổng.</summary>
    Task CreateProjectImportPlannedAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task CancelProjectImportPlannedAsync(WarehouseTransaction transaction, CancellationToken ct = default);

    /// <summary>Ghi dự kiến xuất từ tồn dự án (phiếu nháp/chờ duyệt).</summary>
    Task CreateProjectExportPlannedAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task CancelProjectExportPlannedAsync(WarehouseTransaction transaction, CancellationToken ct = default);

    Task ApplyApprovedImportAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Hoàn tác tồn kho của phiếu nhập đã duyệt (trả về trạng thái chờ duyệt).</summary>
    Task ReverseApprovedImportAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ApplyApprovedExportAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Hoàn tác tồn kho của phiếu xuất đã duyệt (trả về trạng thái chờ duyệt).</summary>
    Task ReverseApprovedExportAsync(WarehouseTransaction transaction, CancellationToken ct = default);

    /// <summary>Ghi dự kiến hoàn trả về kho dự án (phiếu nháp/chờ duyệt).</summary>
    Task CreateProjectExportReturnPlannedAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task CancelProjectExportReturnPlannedAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Hoàn trả vật tư về kho dự án khi duyệt phiếu hoàn trả theo phiếu xuất.</summary>
    Task ApplyApprovedExportReturnAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Hoàn tác tồn kho của phiếu hoàn trả theo phiếu xuất đã duyệt.</summary>
    Task ReverseApprovedExportReturnAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ApplyDirectIssueAsync(WarehouseTransaction importTransaction, CancellationToken ct = default);
    /// <summary>
    /// Chốt dự kiến xuất thẳng: tạo phiếu XK pending gắn NK (không trừ tồn kho).
    /// </summary>
    Task EnsurePendingDirectExportAsync(WarehouseTransaction importTransaction, CancellationToken ct = default);
    /// <summary>
    /// Tạo phiếu XK pending cho mọi phiếu nhận xuất thẳng đã chốt nhưng chưa có XK (heal).
    /// </summary>
    Task HealPendingDirectExportsAsync(CancellationToken ct = default);
    Task ApplyTransferAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ReverseTransferAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Hoàn trả từ kho dự án về kho tổng khi duyệt phiếu chuyển.</summary>
    Task ApplyReturnToGeneralAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ReverseReturnToGeneralAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Xuất vật tư từ Kho vật tư phụ cho dự án (nhập kho dự án).</summary>
    Task ApplyFactoryToProjectAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ReverseFactoryToProjectAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Xuất vật tư từ Kho tồn cho dự án (nhập kho dự án).</summary>
    Task ApplyGeneralToProjectAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ReverseGeneralToProjectAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    /// <summary>Hoàn trả vật tư từ kho dự án về Kho vật tư phụ khi duyệt phiếu chuyển.</summary>
    Task ApplyReturnToFactoryAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ReverseReturnToFactoryAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ApplyCrossProjectTransferAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ReverseCrossProjectTransferAsync(WarehouseTransaction transaction, CancellationToken ct = default);
    Task ApplyProjectCloseTransferAsync(string projectCode, CancellationToken ct = default);

    /// <summary>Điều chỉnh tồn dự án sau kiểm kê (+ diff / − |diff|).</summary>
    Task ApplyStocktakeAdjustmentAsync(
        string projectCode, string materialCode, decimal diffQty, CancellationToken ct = default);

    Task<decimal> GetAvailableQtyAsync(string warehouseId, string materialCode, CancellationToken ct = default);
    Task<string> GetGeneralWarehouseIdAsync(CancellationToken ct = default);
    Task EnsureGeneralWarehouseAsync(string? warehouseId = null, CancellationToken ct = default);
    Task<string> GetFactoryWarehouseIdAsync(CancellationToken ct = default);
    Task EnsureFactoryWarehouseAsync(string? warehouseId = null, CancellationToken ct = default);
    Task<decimal> GetFactoryLatestImportPriceAsync(string materialCode, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, decimal>> GetFactoryLatestImportPricesBatchAsync(
        IEnumerable<string> materialCodes,
        CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, LatestImportPricing>> GetFactoryLatestImportPricingBatchAsync(
        IEnumerable<string> materialCodes,
        CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, LatestImportPricing>> GetGeneralLatestImportPricingBatchAsync(
        IEnumerable<string> materialCodes,
        CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, LatestImportPricing>> GetProjectLatestImportPricingBatchAsync(
        string sourceProjectCode,
        IEnumerable<string> materialCodes,
        CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, decimal>> GetGeneralTransferUnitPricesBatchAsync(
        IEnumerable<string> materialCodes,
        CancellationToken ct = default);

    /// <summary>
    /// Tính đơn giá xuất kho dự án theo FIFO từ các lô nhập/chuyển đến/hoàn trả đã duyệt của dự án.
    /// Trả về 0 nếu không có lô nhập nào có đơn giá > 0 phủ được số lượng xuất.
    /// </summary>
    Task<decimal> ComputeProjectFifoUnitPriceAsync(
        string projectCode,
        string materialCode,
        decimal quantity,
        decimal? exportKgPerUnit = null,
        CancellationToken ct = default);

    /// <summary>Điều chỉnh số lượng tồn kho công ty (wh-general / wh-factory) theo delta (+ / -).</summary>
    Task AdjustWarehouseQtyAsync(
        string warehouseId,
        string materialCode,
        decimal delta,
        CancellationToken ct = default);

    Task<bool> IsCompanyWarehouseIdAsync(string? warehouseId, CancellationToken ct = default);
}
