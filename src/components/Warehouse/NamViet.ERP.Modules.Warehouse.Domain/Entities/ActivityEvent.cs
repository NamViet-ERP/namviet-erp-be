namespace NamViet.ERP.Modules.Warehouse.Domain.Entities;

/// <summary>
/// Append-only activity / notification log — reusable across modules (purchasing, wms, …).
/// </summary>
public class ActivityEvent
{
    public long Id { get; set; }
    public DateTime OccurredAt { get; set; } = DateTime.UtcNow;

    public Guid? ActorUserId { get; set; }
    public string ActorName { get; set; } = string.Empty;

    /// <summary>Logical module key, e.g. purchasing, wms.</summary>
    public string Module { get; set; } = string.Empty;

    /// <summary>Stable action key, e.g. po.created, import.approved.</summary>
    public string Action { get; set; } = string.Empty;

    public string? EntityType { get; set; }
    public string? EntityCode { get; set; }

    /// <summary>Human-readable description shown in the feed.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Short badge label, e.g. Đơn đặt hàng / KHMH / Phiếu nhập hàng.</summary>
    public string CategoryLabel { get; set; } = string.Empty;
}

public static class ActivityModules
{
    public const string Purchasing = "purchasing";
    public const string Wms = "wms";
}

public static class ActivityActions
{
    public const string PlanCreated = "plan.created";
    public const string PlanUpdated = "plan.updated";
    public const string PlanDeleted = "plan.deleted";
    public const string PoCreated = "po.created";
    public const string PoUpdated = "po.updated";
    public const string PoSubmitted = "po.submitted";
    public const string PoApprovedL1 = "po.approved_l1";
    public const string PoApprovedL2 = "po.approved_l2";
    public const string PoRejected = "po.rejected";
    public const string PoApproved = "po.approved";
    public const string PoUnapproved = "po.unapproved";
    public const string PoPlaced = "po.placed";
    public const string PoCancelled = "po.cancelled";
    public const string PoCommented = "po.commented";
    public const string ImportCreated = "import.created";
    public const string ImportSubmitted = "import.submitted";
    public const string ImportApproved = "import.approved";
    public const string ImportUnapproved = "import.unapproved";
    public const string ImportCancelledToDraft = "import.cancelled_to_draft";
    public const string ImportDeleted = "import.deleted";
    public const string ExportCreated = "export.created";
    public const string ExportSubmitted = "export.submitted";
    public const string ExportApproved = "export.approved";
    public const string ExportDeleted = "export.deleted";
    public const string TransferCreated = "transfer.created";
    public const string TransferSubmitted = "transfer.submitted";
    public const string TransferApproved = "transfer.approved";
    public const string TransferDeleted = "transfer.deleted";
    public const string ReturnCreated = "return.created";
    public const string ReturnApproved = "return.approved";
    public const string StocktakeCreated = "stocktake.created";
    public const string StocktakeApproved = "stocktake.approved";
    public const string DefectCreated = "defect.created";
    public const string DefectApproved = "defect.approved";
    public const string ContractCreated = "contract.created";
    public const string EstimateCreated = "estimate.created";
    public const string PaymentCreated = "payment.created";
    public const string PaymentSubmitted = "payment.submitted";
    public const string PaymentPaid = "payment.paid";
    public const string PaymentCancelled = "payment.cancelled";
}

public static class ActivityCategories
{
    public const string Plan = "KHMH";
    public const string Order = "Đơn đặt hàng";
    public const string Import = "Phiếu nhập hàng";
    public const string Export = "Phiếu xuất kho";
    public const string Transfer = "Phiếu chuyển kho";
    public const string ExportReturn = "Phiếu hoàn trả";
    public const string Stocktake = "Phiếu kiểm kê";
    public const string Defect = "Phiếu hàng lỗi";
    public const string Contract = "Hợp đồng";
    public const string Estimate = "Dự toán";
    public const string Payment = "DNTT";
}
