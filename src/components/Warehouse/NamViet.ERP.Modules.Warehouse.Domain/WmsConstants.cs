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

    /// <summary>Cấu hình thứ tự sắp xếp vật tư toàn hệ thống theo tiền tố mã vật tư (kéo thả).</summary>
    public const string MaterialSortOrder = "material_sort_order";
}

public static class WmsWarehouseIds
{
    public const string General = "wh-general";
    public const string Factory = "wh-factory";
}

public static class FactoryExportPurposes
{
    public const string Manufacture = "che_tao";
    public const string Installation = "lap_dat";

    public static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase)
    {
        Manufacture,
        Installation,
    };

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (string.Equals(trimmed, Manufacture, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "CHẾ TẠO", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "CHE TAO", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "che tao", StringComparison.OrdinalIgnoreCase))
            return Manufacture;

        if (string.Equals(trimmed, Installation, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "LẮP ĐẶT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "LAP DAT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "lap dat", StringComparison.OrdinalIgnoreCase))
            return Installation;

        return null;
    }

    public static bool TryNormalize(string? value, out string? normalized)
    {
        normalized = Normalize(value);
        return normalized is not null;
    }

    public static string? DisplayLabel(string? value) => Normalize(value) switch
    {
        Manufacture => "CHẾ TẠO",
        Installation => "LẮP ĐẶT",
        _ => null,
    };
}

public static class MaterialCategoryCodes
{
    public const string Uncategorized = "UNCATEGORIZED";
}
