namespace NamViet.ERP.SharedKernel.Authorization;

public static class RolePermissionTemplates
{
    public const string AdminRole = "Admin";
    public const string PmRole = "PM";
    public const string HrRole = "HR";
    public const string WarehouseRole = "Warehouse_Keeper";
    public const string StaffRole = "Staff";
    public const string BodRole = "BOD";
    public const string AccountantRole = "Accountant";
    public const string ProcurementRole = "Procurement";
    /** Trưởng cung ứng — duyệt cấp 1 KHMH / mua phát sinh. */
    public const string ProcurementLeadRole = "Procurement_Lead";
    /** Sếp cung ứng — duyệt cấp 2 KHMH / mua phát sinh. */
    public const string ProcurementBossRole = "Procurement_Boss";
    /** Người phòng Dự án — lập dự toán vật tư. */
    public const string ProjectRole = "Project";
    /** Người phòng Sản xuất — lập dự toán vật tư. */
    public const string ProductionRole = "Production";
    /** Trưởng phòng — duyệt cấp 1 KHMH / dự toán, duyệt nghỉ phép, quản lý phòng ban. */
    public const string DepartmentManagerRole = "Department_Manager";

    private static readonly string[] CorePermissions =
    [
        "core.profile.view",
    ];

    private static readonly string[] HrmPermissions =
    [
        "hrm.employees.view:all",
        "hrm.employees.view:own",
        "hrm.employees.create",
        "hrm.employees.update",
        "hrm.members.settings.view",
        "hrm.members.settings.update",
        "hrm.candidates.view:all",
        "hrm.candidates.create",
        "hrm.candidates.update",
        "hrm.candidates.delete",
        "hrm.recruitment.positions.view",
        "hrm.recruitment.positions.create",
        "hrm.recruitment.positions.update",
        "hrm.recruitment.positions.delete",
        "hrm.recruitment.plans.view",
        "hrm.recruitment.plans.create",
        "hrm.recruitment.plans.update",
        "hrm.recruitment.plans.delete",
        "hrm.recruitment.costs.view",
        "hrm.recruitment.costs.create",
        "hrm.recruitment.costs.update",
        "hrm.recruitment.costs.delete",
        "hrm.recruitment.reports.view",
        "hrm.recruitment.reports.export",
    ];

    /** Xem HRM — không CUD. */
    private static readonly string[] HrmViewOnlyPermissions =
    [
        "hrm.employees.view:all",
        "hrm.employees.view:own",
        "hrm.members.settings.view",
        "hrm.candidates.view:all",
        "hrm.recruitment.positions.view",
        "hrm.recruitment.plans.view",
        "hrm.recruitment.costs.view",
        "hrm.recruitment.reports.view",
        "hrm.recruitment.reports.export",
    ];

    /** Xem toàn bộ phân hệ kho — không CUD. */
    private static readonly string[] WmsViewOnlyPermissions =
    [
        "wms.dashboard.view",
        "wms.warehouse_projects.view",
        "wms.stock.view:all",
        "wms.projects.view:all",
        "wms.materials.view:all",
        "wms.services.view:all",
        "wms.imports.view:all",
        "wms.exports.view:all",
        "wms.transfers.view:all",
        "wms.export_returns.view:all",
        "wms.defects.view:all",
        "wms.stocktakes.view:all",
        "wms.suppliers.view:all",
        "wms.categories.view:all",
        "wms.material_units.view:all",
        "wms.material_origins.view:all",
        "wms.reports.view:all",
        "wms.prices.view",
    ];

    /** Xem mua hàng — không CUD. */
    private static readonly string[] PurchasingViewOnlyPermissions =
    [
        "purchasing.dashboard.view",
        "purchasing.suppliers.view",
        "purchasing.plans.view",
        "purchasing.factory.view",
        "purchasing.orders.view",
        "purchasing.payments.view",
        "purchasing.documents.view",
        "purchasing.contracts.view",
        "purchasing.warranties.view",
        "purchasing.estimates.view",
        "purchasing.rfq.view",
        "purchasing.pricebook.view",
        "purchasing.pricebook.items.view",
        "purchasing.pricebook.matrix.view",
        "purchasing.pricebook.groups.view",
        "purchasing.pricebook.estimates.view",
        "purchasing.pricebook.margins.view",
        "purchasing.supplier_price_book.view",
        "purchasing.settings.view",
        "purchasing.arrival_plans.view",
    ];

    private static readonly string[] PurchasingWritePermissions =
    [
        "purchasing.dashboard.view",
        "purchasing.suppliers.view",
        "purchasing.plans.view",
        "purchasing.plans.create",
        "purchasing.plans.update",
        "purchasing.plans.import",
        "purchasing.plans.submit",
        "purchasing.plans.remake",
        "purchasing.factory.view",
        "purchasing.factory.create",
        "purchasing.factory.update",
        "purchasing.arrival_plans.view",
        "purchasing.orders.view",
        "purchasing.orders.create",
        "purchasing.orders.update",
        "purchasing.orders.submit",
        "purchasing.orders.place",
        "purchasing.payments.view",
        "purchasing.payments.create",
        "purchasing.payments.submit",
        "purchasing.payments.cancel",
        "purchasing.documents.view",
        "purchasing.contracts.view",
        "purchasing.contracts.create",
        "purchasing.contracts.update",
        "purchasing.warranties.view",
        "purchasing.warranties.create",
        "purchasing.warranties.update",
        "purchasing.estimates.view",
        "purchasing.estimates.create",
        "purchasing.estimates.update",
        "purchasing.rfq.view",
        "purchasing.rfq.create",
        "purchasing.rfq.update",
        "purchasing.pricebook.view",
        "purchasing.pricebook.items.view",
        "purchasing.pricebook.matrix.view",
        "purchasing.pricebook.groups.view",
        "purchasing.pricebook.estimates.view",
        "purchasing.pricebook.margins.view",
        "purchasing.pricebook.update",
        "purchasing.supplier_price_book.view",
        "purchasing.supplier_price_book.create",
        "purchasing.settings.view",
        "wms.suppliers.view:all",
        "wms.projects.view:all",
        "wms.services.view:all",
        "wms.services.create",
        "wms.services.update",
    ];

    private static readonly string[] PmPermissions =
    [
        ..CorePermissions,
        ..WmsViewOnlyPermissions,
        "wms.warehouse_projects.operate_all",
        "wms.projects.create",
        "wms.projects.update",
        "wms.imports.approve",
        "wms.exports.approve",
        "wms.transfers.approve",
        "wms.export_returns.approve",
        "wms.defects.approve",
        "wms.stocktakes.approve",
        "wms.reports.export",
        "purchasing.plans.view",
        "purchasing.orders.view",
        "purchasing.estimates.approve_l1",
        "cskh.dashboard.view",
        "cskh.projects.update",
        "cskh.settings.update",
    ];

    private static readonly string[] WarehousePermissions =
    [
        ..CorePermissions,
        "wms.dashboard.view",
        "wms.warehouse_projects.view",
        "wms.stock.view:all",
        "wms.projects.view:all",
        "wms.projects.create",
        "wms.projects.update",
        "wms.materials.view:all",
        "wms.materials.create",
        "wms.materials.update",
        "wms.services.view:all",
        "wms.services.create",
        "wms.services.update",
        "wms.imports.view:all",
        // Tạo / xóa / chốt dự kiến: bên cung ứng trên PO. Thủ kho: sửa dự kiến + duyệt thực tế.
        "wms.imports.update",
        "wms.imports.approve",
        "wms.exports.view:all",
        "wms.exports.create",
        "wms.exports.update",
        "wms.exports.approve",
        "wms.transfers.view:all",
        "wms.transfers.create",
        "wms.transfers.approve",
        "wms.export_returns.view:all",
        "wms.export_returns.create",
        "wms.export_returns.approve",
        "wms.defects.view:all",
        "wms.defects.create",
        "wms.defects.approve",
        "wms.stocktakes.view:all",
        "wms.stocktakes.create",
        "wms.stocktakes.approve",
        "wms.suppliers.view:all",
        "wms.suppliers.create",
        "wms.suppliers.update",
        "wms.categories.view:all",
        "wms.categories.create",
        "wms.categories.update",
        "wms.material_units.view:all",
        "wms.material_units.create",
        "wms.material_units.update",
        "wms.material_origins.view:all",
        "wms.material_origins.create",
        "wms.material_origins.update",
        "wms.reports.view:all",
        "wms.reports.export",
        // Không có wms.prices.view — ẩn giá
        "purchasing.arrival_plans.view",
        "purchasing.factory.view",
    ];

    private static readonly string[] StaffPermissions =
    [
        "core.profile.view",
        "hrm.employees.view:own",
        "wms.dashboard.view",
        "wms.stock.view:all",
    ];

    private static readonly string[] ProjectProductionPermissions =
    [
        ..StaffPermissions,
        "wms.projects.view:all",
    ];

    private static readonly string[] BodPermissions =
    [
        ..CorePermissions,
        ..WmsViewOnlyPermissions,
        "wms.warehouse_projects.operate_all",
        ..PurchasingViewOnlyPermissions,
        ..HrmViewOnlyPermissions,
        "cskh.dashboard.view",
        "purchasing.plans.approve_l2",
        "purchasing.plans.reject",
        "wms.suppliers.approve",
        "purchasing.orders.approve_l2",
        "purchasing.orders.reject",
        "purchasing.supplier_price_book.approve",
    ];

    private static readonly string[] DepartmentManagerPermissions =
    [
        ..CorePermissions,
        ..WmsViewOnlyPermissions,
        "wms.warehouse_projects.operate_all",
        ..PurchasingViewOnlyPermissions,
        "hrm.employees.view:all",
        "cskh.dashboard.view",
        "cskh.projects.update",
        "cskh.settings.update",
        "purchasing.plans.approve_l1",
        "purchasing.plans.reject",
        "purchasing.estimates.approve_l1",
        "purchasing.orders.approve_l2",
        "purchasing.orders.reject",
        "wms.projects.create",
        "wms.projects.update",
        "purchasing.supplier_price_book.create",
        "purchasing.supplier_price_book.approve",
    ];

    /** Kế toán: chỉ xem mua hàng + kho (có giá), xuất báo cáo kho và cập nhật hóa đơn nhập kho. */
    private static readonly string[] AccountantPermissions =
    [
        ..CorePermissions,
        ..PurchasingViewOnlyPermissions,
        ..WmsViewOnlyPermissions,
        "wms.warehouse_projects.operate_all",
        "wms.imports.invoice",
        "wms.imports.invoice_confirm",
        "wms.reports.export",
        "purchasing.payments.pay",
    ];

    /** Cung ứng: toàn quyền mua hàng; tạo/sửa/chốt phiếu nhập trên PO (có giá); không duyệt thực tế. */
    private static readonly string[] ProcurementPermissions =
    [
        ..CorePermissions,
        ..PurchasingWritePermissions,
        ..WmsViewOnlyPermissions,
        "wms.warehouse_projects.operate_all",
        "wms.imports.create",
        "wms.imports.update",
        "wms.imports.cancel_pending",
    ];

    /** Trưởng cung ứng: quyền cung ứng + duyệt L1 KHMH/PO + từ chối. */
    private static readonly string[] ProcurementLeadPermissions =
    [
        ..ProcurementPermissions,
        "purchasing.plans.approve_l1",
        "purchasing.plans.reject",
        "purchasing.orders.approve_l1",
        "purchasing.orders.reject",
    ];

    /** Sếp: xem mua hàng + duyệt L2 KHMH/PO + từ chối. */
    private static readonly string[] ProcurementBossPermissions =
    [
        ..CorePermissions,
        ..PurchasingViewOnlyPermissions,
        "purchasing.plans.approve_l2",
        "purchasing.plans.reject",
        "purchasing.orders.approve_l2",
        "purchasing.orders.reject",
        "wms.suppliers.approve",
        ..WmsViewOnlyPermissions,
        "wms.warehouse_projects.operate_all",
    ];

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ByIdentityRoleName { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [AdminRole] = PermissionCatalog.All.ToList(),
            [PmRole] = PmPermissions,
            [HrRole] = CorePermissions.Concat(HrmPermissions).ToList(),
            [WarehouseRole] = WarehousePermissions,
            [StaffRole] = StaffPermissions,
            [BodRole] = BodPermissions,
            [AccountantRole] = AccountantPermissions,
            [ProcurementRole] = ProcurementPermissions,
            [ProcurementLeadRole] = ProcurementLeadPermissions,
            [ProcurementBossRole] = ProcurementBossPermissions,
            [ProjectRole] =
            [
                ..ProjectProductionPermissions,
                "wms.warehouse_projects.operate_all",
                "cskh.dashboard.view",
                "cskh.projects.update",
                "wms.services.view:all",
                "purchasing.pricebook.view",
                "purchasing.pricebook.items.view",
                "purchasing.pricebook.matrix.view",
                "purchasing.pricebook.groups.view",
                "purchasing.pricebook.estimates.view",
                "purchasing.pricebook.margins.view",
                "purchasing.supplier_price_book.view",
                "purchasing.supplier_price_book.create",
                "purchasing.rfq.view",
                "purchasing.estimates.view",
                "purchasing.estimates.approve_l1",
            ],
            [ProductionRole] =
            [
                ..ProjectProductionPermissions,
                "purchasing.factory.view",
                "purchasing.factory.create",
                "purchasing.factory.update",
            ],
            [DepartmentManagerRole] = DepartmentManagerPermissions,
        };

    public static IReadOnlyList<string> ForIdentityRole(string? roleName) =>
        roleName is not null && ByIdentityRoleName.TryGetValue(roleName, out var permissions)
            ? permissions
            : [];

    /** Roles whose permission claims should be replaced to match templates (not only additive). */
    public static IReadOnlyList<string> RolesToResync { get; } =
    [
        WarehouseRole,
        AccountantRole,
        ProcurementRole,
        ProcurementLeadRole,
        ProcurementBossRole,
        PmRole,
        ProjectRole,
        ProductionRole,
        BodRole,
        DepartmentManagerRole,
    ];
}
