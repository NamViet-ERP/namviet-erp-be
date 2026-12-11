namespace NamViet.ERP.Modules.Warehouse.Domain;

public static class WmsSettingsKeys
{
    public const string GeneralWarehouseId = "general_warehouse_id";
    public const string FactoryWarehouseId = "factory_warehouse_id";

    /// <summary>Thiết lập module NCC — lưu JSON một dòng, đọc theo default trong code nếu chưa có.</summary>
    public const string SupplierModule = "supplier_module";

    /// <summary>Cấu hình hệ số markup chào thầu của sổ giá (Boss Markup Settings).</summary>
    public const string PriceBookMarkup = "pricebook_markup_settings";

    /// <summary>Cấu hình số đợt thanh toán tối đa của đơn mua hàng (PO).</summary>
    public const string PoInstallmentSettings = "po_installment_settings";

    /// <summary>Cấu hình sổ giá nhà cung cấp (ngưỡng lệch giá, cảnh báo sắp hết hạn, ...).</summary>
    public const string SupplierPriceBookSettings = "supplier_price_book_settings";
}

public static class WmsWarehouseIds
{
    public const string General = "wh-general";
    public const string Factory = "wh-factory";
}

public static class MaterialCategoryCodes
{
    public const string Uncategorized = "UNCATEGORIZED";
}
