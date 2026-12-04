using NamViet.ERP.SharedKernel.Entities;

namespace NamViet.ERP.Modules.Warehouse.Domain.Entities;

/// <summary>Hồ sơ bảo hành theo dòng PO (sau khi nhận hàng).</summary>
public class PurchaseWarranty : BaseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Code { get; set; } = string.Empty;
    public string PoCode { get; set; } = string.Empty;
    public int PoItemId { get; set; }
    public string? ProjectCode { get; set; }
    public string? PlanCode { get; set; }
    public int? SupplierId { get; set; }
    public string? SupplierName { get; set; }
    public string? MaterialCode { get; set; }
    public string MaterialName { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public int WarrantyMonths { get; set; }
    /// <summary><see cref="PurchaseWarrantyAnchorTypes"/> — delivery | acceptance.</summary>
    public string AnchorType { get; set; } = PurchaseWarrantyAnchorTypes.Delivery;
    public DateOnly? DeliveryDate { get; set; }
    public DateOnly? AcceptanceDate { get; set; }
    public DateOnly? WarrantyEndDate { get; set; }
    /// <summary><see cref="PurchaseWarrantyStatuses"/>.</summary>
    public string Status { get; set; } = PurchaseWarrantyStatuses.PendingAnchor;
    public string? ImportTicketCode { get; set; }

    public PurchaseOrder? PurchaseOrder { get; set; }
    public PurchaseOrderItem? PurchaseOrderItem { get; set; }
    public ICollection<PurchaseWarrantyClaim> Claims { get; set; } = [];

    public static string GenerateCode(int sequence) => $"BH-{sequence:D4}";

    public static DateOnly ComputeEndDate(DateOnly start, int months) =>
        start.AddMonths(months).AddDays(-1);

    public void Recalculate(DateOnly today)
    {
        DateOnly? anchor = string.Equals(AnchorType, PurchaseWarrantyAnchorTypes.Acceptance, StringComparison.OrdinalIgnoreCase)
            ? AcceptanceDate
            : DeliveryDate;

        if (anchor is null || WarrantyMonths <= 0)
        {
            WarrantyEndDate = null;
            Status = PurchaseWarrantyStatuses.PendingAnchor;
            return;
        }

        WarrantyEndDate = ComputeEndDate(anchor.Value, WarrantyMonths);
        Status = WarrantyEndDate.Value < today
            ? PurchaseWarrantyStatuses.Expired
            : PurchaseWarrantyStatuses.Active;
    }
}

/// <summary>Phiếu bảo hành hoặc phiếu khiếu nại gắn hồ sơ BH.</summary>
public class PurchaseWarrantyClaim : BaseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TicketCode { get; set; } = string.Empty;
    public Guid WarrantyId { get; set; }
    /// <summary><see cref="PurchaseWarrantyClaimKinds"/> — warranty | complaint.</summary>
    public string Kind { get; set; } = PurchaseWarrantyClaimKinds.Warranty;
    /// <summary><see cref="PurchaseWarrantyClaimStatuses"/>.</summary>
    public string Status { get; set; } = PurchaseWarrantyClaimStatuses.Draft;
    /// <summary>Nguyên nhân / mô tả lỗi (nhập tay).</summary>
    public string Reason { get; set; } = string.Empty;
    public string? Note { get; set; }
    /// <summary><see cref="PurchaseWarrantyDefectTypes"/> — phiếu khiếu nại.</summary>
    public string? DefectType { get; set; }
    /// <summary><see cref="PurchaseWarrantySeverities"/> — phiếu khiếu nại.</summary>
    public string? Severity { get; set; }
    public Guid CreatedById { get; set; }
    public string CreatedByName { get; set; } = string.Empty;
    public DateTime? SubmittedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    /// <summary>Đánh giá dịch vụ BH NCC khi đóng phiếu (1–5).</summary>
    public int? ServiceRating { get; set; }
    public string? ServiceNote { get; set; }

    // Phase 2: Real-world claim tracking & supplier progress
    public decimal? AffectedQuantity { get; set; }
    public string? SerialNumber { get; set; }
    public DateOnly? SentToSupplierDate { get; set; }
    public string? SupplierContact { get; set; }
    public DateOnly? ExpectedReturnDate { get; set; }
    /// <summary><see cref="PurchaseWarrantyResolutions"/> — repair | replace | refund | reject.</summary>
    public string? Resolution { get; set; }
    public string? ResolutionNote { get; set; }

    public PurchaseWarranty? Warranty { get; set; }
    public ICollection<PurchaseWarrantyClaimAttachment> Attachments { get; set; } = [];

    public static string GenerateTicketCode(int sequence, string kind) =>
        string.Equals(kind, PurchaseWarrantyClaimKinds.Complaint, StringComparison.OrdinalIgnoreCase)
            ? $"KN-{sequence:D4}"
            : $"PBH-{sequence:D4}";
}

/// <summary>Tài liệu / ảnh minh chứng đính kèm phiếu bảo hành hoặc khiếu nại.</summary>
public class PurchaseWarrantyClaimAttachment : BaseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClaimId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string UploadedByName { get; set; } = string.Empty;
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;

    public PurchaseWarrantyClaim? Claim { get; set; }
}

public static class PurchaseWarrantyAnchorTypes
{
    public const string Delivery = "delivery";
    public const string Acceptance = "acceptance";

    public static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        Delivery, Acceptance,
    };
}

public static class PurchaseWarrantyStatuses
{
    public const string PendingAnchor = "pending_anchor";
    public const string Active = "active";
    public const string Expired = "expired";
    public const string Void = "void";
}

public static class PurchaseWarrantyClaimStatuses
{
    public const string Draft = "draft";
    public const string Submitted = "submitted";
    public const string InProgress = "in_progress";
    public const string Closed = "closed";
    public const string Cancelled = "cancelled";

    public static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        Draft, Submitted, InProgress, Closed, Cancelled,
    };
}

public static class PurchaseWarrantyResolutions
{
    public const string Repair = "repair";
    public const string Replace = "replace";
    public const string Refund = "refund";
    public const string Reject = "reject";

    public static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        Repair, Replace, Refund, Reject,
    };
}

public static class PurchaseWarrantyClaimKinds
{
    public const string Warranty = "warranty";
    public const string Complaint = "complaint";

    public static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        Warranty, Complaint,
    };
}

public static class PurchaseWarrantyDefectTypes
{
    public const string Physical = "physical";
    public const string Spec = "spec";
    public const string Functional = "functional";

    public static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        Physical, Spec, Functional,
    };
}

public static class PurchaseWarrantySeverities
{
    public const string High = "high";
    public const string Medium = "medium";
    public const string Low = "low";

    public static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        High, Medium, Low,
    };
}
