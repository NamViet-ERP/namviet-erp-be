using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;

namespace NamViet.ERP.Api.Application.Services.Wms;

internal static class WmsVoucherAuditHelper
{
    /// <summary>Writes a WMS delete/cancel activity event for a deleted warehouse voucher.</summary>
    public static Task WriteDeletedAsync(
        IActivityEventWriter activity,
        string action,
        string categoryLabel,
        string entityType,
        string voucherNoun,
        WarehouseTransaction transaction,
        CancellationToken ct)
    {
        var message = string.IsNullOrWhiteSpace(transaction.ProjectCode)
            ? $"Đã hủy {voucherNoun} [{transaction.TicketCode}]"
            : $"Đã hủy {voucherNoun} [{transaction.TicketCode}] · {transaction.ProjectCode}";

        return activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Wms,
            action,
            message,
            categoryLabel,
            EntityType: entityType,
            EntityCode: transaction.TicketCode), ct);
    }
}
