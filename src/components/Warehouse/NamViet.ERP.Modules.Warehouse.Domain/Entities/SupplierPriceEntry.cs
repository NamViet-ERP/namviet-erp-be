using NamViet.ERP.SharedKernel.Entities;

namespace NamViet.ERP.Modules.Warehouse.Domain.Entities;

public static class SupplierPriceStatuses
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Rejected = "Rejected";
    public const string Superseded = "Superseded";
    public const string Expired = "Expired";
}

public static class SupplierPriceSources
{
    public const string Manual = "Manual";
    public const string Import = "Import";
    public const string Rfq = "Rfq";
    public const string Po = "Po";
}

/// <summary>Bảng giá nhà cung cấp theo vật tư, đơn vị tính và hiệu lực thời gian.</summary>
public class SupplierPriceEntry : BaseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string MaterialCode { get; set; } = string.Empty;
    public string MaterialName { get; set; } = string.Empty;
    public int? SupplierId { get; set; }
    public string? SupplierName { get; set; }
    public string Unit { get; set; } = string.Empty;
    public decimal? KgPerUnit { get; set; }
    public decimal UnitPrice { get; set; }
    public string Currency { get; set; } = "VND";
    public bool VatIncluded { get; set; }
    public decimal? VatRate { get; set; }
    public decimal? MinQty { get; set; }
    public int? LeadTimeDays { get; set; }
    public DateOnly ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public string Status { get; set; } = SupplierPriceStatuses.Pending;
    public string Source { get; set; } = SupplierPriceSources.Manual;
    public string? Note { get; set; }
    public string? RejectReason { get; set; }
    public string? PriceDeviationReason { get; set; }
    public string? ImageUrl { get; set; }
    public Guid CreatedById { get; set; }
    public string CreatedByName { get; set; } = string.Empty;
    public Guid? ApprovedById { get; set; }
    public string? ApprovedByName { get; set; }
    public DateTime? ApprovedAt { get; set; }
}
