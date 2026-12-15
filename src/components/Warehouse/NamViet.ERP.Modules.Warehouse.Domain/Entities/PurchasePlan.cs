using NamViet.ERP.SharedKernel.Entities;

namespace NamViet.ERP.Modules.Warehouse.Domain.Entities;

public class PurchasePlan : BaseEntity
{
    public string Code { get; set; } = string.Empty;
    public string? ProjectCode { get; set; }

    /// <summary>Phạm vi mua hàng: project (theo dự án) | factory (vật tư phụ kho nhà máy).</summary>
    public string TargetScope { get; set; } = PurchaseTargetScopes.Project;

    /// <summary>Kho đích khi TargetScope = factory (VD: wh-factory).</summary>
    public string? TargetWarehouseId { get; set; }

    /// <summary>plan = KHMH; adhoc = mua hàng phát sinh.</summary>
    public string Kind { get; set; } = PurchasePlanKinds.Plan;

    public string Status { get; set; } = PurchasePlanStatuses.Draft;
    public string? Note { get; set; }

    public Guid? CreatedById { get; set; }
    public string? CreatedByName { get; set; }

    public DateTime? SubmittedAt { get; set; }

    public Guid? L1ApprovedById { get; set; }
    public string? L1ApprovedByName { get; set; }
    public DateTime? L1ApprovedAt { get; set; }

    public Guid? L2ApprovedById { get; set; }
    public string? L2ApprovedByName { get; set; }
    public DateTime? L2ApprovedAt { get; set; }

    public Guid? RejectedById { get; set; }
    public string? RejectedByName { get; set; }
    public DateTime? RejectedAt { get; set; }
    public string? RejectReason { get; set; }

    /// <summary>Phiếu bị từ chối mà phiếu này được lập lại từ đó.</summary>
    public string? RemadeFromCode { get; set; }

    /// <summary>Phiếu nháp mới nhất được lập lại từ phiếu từ chối này.</summary>
    public string? RemadeToCode { get; set; }

    /// <summary>Mã KHMH gốc của chuỗi phiên bản điều chỉnh (Revision).</summary>
    public string? RootPlanCode { get; set; }
    public int RevisionNumber { get; set; } = 1;
    /// <summary>Mã KHMH trước đó mà phiên bản này điều chỉnh.</summary>
    public string? SupersedesPlanCode { get; set; }
    /// <summary>Mã KHMH mới hơn đã thay thế phiên bản này.</summary>
    public string? SupersededByPlanCode { get; set; }
    public bool IsLatestRevision { get; set; } = true;
    /// <summary>Số phiên bản hiện hành áp dụng tại chỗ (in-place revision), mặc định 1.</summary>
    public int CurrentRevisionNumber { get; set; } = 1;

    public decimal BudgetTotal { get; set; }
    public decimal ProposalTotal { get; set; }
    public decimal PurchaseTotal { get; set; }
    public decimal PaidTotal { get; set; }

    public Project? Project { get; set; }
    public ICollection<PurchasePlanLine> Lines { get; set; } = [];
    public ICollection<PurchaseOrder> PurchaseOrders { get; set; } = [];
    public ICollection<PurchasePlanRevision> Revisions { get; set; } = [];
}

public static class PurchaseTargetScopes
{
    public const string Project = "project";
    public const string Factory = "factory";

    public static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase)
    {
        Project, Factory,
    };

    public static bool IsValid(string? scope) =>
        !string.IsNullOrWhiteSpace(scope) && All.Contains(scope.Trim());

    public static string Normalize(string? scope) =>
        string.Equals(scope?.Trim(), Factory, StringComparison.OrdinalIgnoreCase)
            ? Factory
            : Project;
}

public static class PurchasePlanKinds
{
    public const string Plan = "plan";
    public const string Adhoc = "adhoc";

    public static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase)
    {
        Plan, Adhoc,
    };

    public static bool IsValid(string? kind) =>
        !string.IsNullOrWhiteSpace(kind) && All.Contains(kind.Trim());
}

public static class PurchasePlanStatuses
{
    public const string Draft = "draft";
    public const string PendingL1 = "pending_l1";
    public const string PendingL2 = "pending_l2";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Closed = "closed";
    public const string Superseded = "superseded";

    /** Legacy — migrated to approved. */
    public const string ActiveLegacy = "active";

    public static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase)
    {
        Draft, PendingL1, PendingL2, Approved, Rejected, Closed, Superseded,
    };

    public static bool IsEditable(string status) =>
        string.Equals(status, Draft, StringComparison.OrdinalIgnoreCase);

    public static bool CanCreatePurchaseOrder(string status) =>
        string.Equals(status, Approved, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, ActiveLegacy, StringComparison.OrdinalIgnoreCase);

    public static bool CanClose(string status) =>
        string.Equals(status, Approved, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, ActiveLegacy, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Phiên bản sửa đổi tại chỗ (in-place revision) của KHMH / MHPS, giữ nguyên PlanCode và PurchasePlanLine.Id.</summary>
public class PurchasePlanRevision
{
    public int Id { get; set; }
    public string PlanCode { get; set; } = string.Empty;
    public int RevisionNumber { get; set; }
    public string Status { get; set; } = PurchasePlanRevisionStatuses.Draft;
    public string? Reason { get; set; }
    public string? Note { get; set; }
    public decimal BudgetTotal { get; set; }
    public decimal PreviousBudgetTotal { get; set; }
    public string LinesJson { get; set; } = "[]";

    public Guid? CreatedById { get; set; }
    public string? CreatedByName { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Guid? SubmittedById { get; set; }
    public string? SubmittedByName { get; set; }
    public DateTime? SubmittedAt { get; set; }

    public Guid? L1ApprovedById { get; set; }
    public string? L1ApprovedByName { get; set; }
    public DateTime? L1ApprovedAt { get; set; }

    public Guid? L2ApprovedById { get; set; }
    public string? L2ApprovedByName { get; set; }
    public DateTime? L2ApprovedAt { get; set; }

    public Guid? RejectedById { get; set; }
    public string? RejectedByName { get; set; }
    public DateTime? RejectedAt { get; set; }
    public string? RejectReason { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public PurchasePlan Plan { get; set; } = null!;
}

public static class PurchasePlanRevisionStatuses
{
    public const string Draft = "draft";
    public const string PendingL1 = "pending_l1";
    public const string PendingL2 = "pending_l2";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
}

public static class PurchasePlanRevisionChangeTypes
{
    public const string Unchanged = "unchanged";
    public const string Modified = "modified";
    public const string Added = "added";
    public const string Removed = "removed";
}
