namespace NamViet.ERP.Modules.Warehouse.Domain.Entities;

/// <summary>Danh mục loại chứng từ bắt buộc theo đợt thanh toán PO (quản lý tại Mua hàng → Thiết lập).</summary>
public class PurchasePaymentDocType
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsSystem { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
