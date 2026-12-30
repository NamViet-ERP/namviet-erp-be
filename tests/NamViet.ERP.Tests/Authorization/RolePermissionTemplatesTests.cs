using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Authorization;

public class RolePermissionTemplatesTests
{
    [Fact]
    public void BodRole_contains_expected_permissions_and_no_admin_rights()
    {
        var permissions = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.BodRole);
        var permSet = permissions.ToHashSet(StringComparer.Ordinal);

        // No duplicates
        Assert.Equal(permissions.Count, permSet.Count);

        // All valid in catalog
        foreach (var perm in permissions)
        {
            Assert.True(PermissionCatalog.IsValid(perm), $"Permission '{perm}' is not defined in PermissionCatalog");
        }

        // Core permissions
        Assert.Contains("core.profile.view", permSet);

        // WMS & Purchasing & Price view
        Assert.Contains("wms.stock.view:all", permSet);
        Assert.Contains("wms.projects.view:all", permSet);
        Assert.Contains("wms.services.view:all", permSet);
        Assert.Contains("wms.prices.view", permSet);
        Assert.Contains("cskh.dashboard.view", permSet);
        Assert.Contains("purchasing.plans.view", permSet);
        Assert.Contains("purchasing.factory.view", permSet);
        Assert.Contains("purchasing.orders.view", permSet);
        Assert.Contains("purchasing.pricebook.view", permSet);

        // HRM view
        Assert.Contains("hrm.employees.view:all", permSet);
        Assert.Contains("hrm.recruitment.costs.view", permSet);
        Assert.Contains("hrm.recruitment.reports.view", permSet);

        // High-level executive approvals (SoD: BOD approves, does NOT pay or create supplier price book)
        Assert.Contains("purchasing.plans.approve_l2", permSet);
        Assert.Contains("purchasing.plans.reject", permSet);
        Assert.Contains("wms.suppliers.approve", permSet);
        Assert.Contains("purchasing.orders.approve_l2", permSet);
        Assert.Contains("purchasing.orders.reject", permSet);
        Assert.Contains("wms.warehouse_projects.operate_all", permSet);
        Assert.DoesNotContain("purchasing.payments.pay", permSet);
        Assert.DoesNotContain("purchasing.supplier_price_book.create", permSet);

        // STRICTLY NO IT admin permissions
        Assert.DoesNotContain("admin.users.create", permSet);
        Assert.DoesNotContain("admin.users.update", permSet);
        Assert.DoesNotContain("admin.users.lock", permSet);
        Assert.DoesNotContain("admin.roles.create", permSet);
        Assert.DoesNotContain("admin.roles.update", permSet);
        Assert.DoesNotContain("admin.roles.delete", permSet);
        Assert.DoesNotContain("admin.roles.permissions.update", permSet);
    }

    [Fact]
    public void DepartmentManagerRole_contains_expected_permissions_and_no_l2_rights()
    {
        var permissions = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.DepartmentManagerRole);
        var permSet = permissions.ToHashSet(StringComparer.Ordinal);

        // No duplicates
        Assert.Equal(permissions.Count, permSet.Count);

        // All valid in catalog
        foreach (var perm in permissions)
        {
            Assert.True(PermissionCatalog.IsValid(perm), $"Permission '{perm}' is not defined in PermissionCatalog");
        }

        // Core permissions
        Assert.Contains("core.profile.view", permSet);

        // WMS & Purchasing view
        Assert.Contains("wms.stock.view:all", permSet);
        Assert.Contains("purchasing.plans.view", permSet);

        // Department manager specific
        Assert.Contains("hrm.employees.view:all", permSet);
        Assert.Contains("cskh.dashboard.view", permSet);
        Assert.Contains("cskh.projects.update", permSet);
        Assert.Contains("cskh.settings.update", permSet);
        Assert.Contains("purchasing.plans.approve_l1", permSet);
        Assert.Contains("purchasing.plans.reject", permSet);
        Assert.Contains("purchasing.estimates.approve_l1", permSet);
        Assert.Contains("purchasing.orders.view", permSet);
        Assert.Contains("purchasing.orders.approve_l2", permSet);
        Assert.Contains("purchasing.orders.reject", permSet);
        Assert.Contains("wms.projects.create", permSet);
        Assert.Contains("wms.projects.update", permSet);

        // STRICTLY NO L2 executive approvals
        Assert.DoesNotContain("purchasing.plans.approve_l2", permSet);
        Assert.DoesNotContain("purchasing.payments.pay", permSet);
        Assert.DoesNotContain("wms.suppliers.approve", permSet);

        // STRICTLY NO IT admin permissions
        Assert.DoesNotContain("admin.users.create", permSet);
        Assert.DoesNotContain("admin.roles.permissions.update", permSet);
    }

    [Fact]
    public void RolesToResync_contains_bod_and_department_manager()
    {
        Assert.Contains(RolePermissionTemplates.BodRole, RolePermissionTemplates.RolesToResync);
        Assert.Contains(RolePermissionTemplates.DepartmentManagerRole, RolePermissionTemplates.RolesToResync);
    }

    [Fact]
    public void ByIdentityRoleName_has_registered_roles()
    {
        Assert.True(RolePermissionTemplates.ByIdentityRoleName.ContainsKey(RolePermissionTemplates.BodRole));
        Assert.True(RolePermissionTemplates.ByIdentityRoleName.ContainsKey(RolePermissionTemplates.DepartmentManagerRole));
    }

    [Fact]
    public void Procurement_role_can_submit_po_but_cannot_self_approve()
    {
        var permissions = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementRole);
        Assert.Contains("purchasing.orders.view", permissions);
        Assert.Contains("purchasing.orders.submit", permissions);
        Assert.DoesNotContain("purchasing.orders.approve", permissions);
        Assert.DoesNotContain("purchasing.orders.approve_l1", permissions);
        Assert.DoesNotContain("purchasing.orders.approve_l2", permissions);
        Assert.DoesNotContain("purchasing.orders.reject", permissions);
    }

    [Fact]
    public void ProcurementLead_role_has_po_approve_l1_and_reject_only()
    {
        var permissions = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementLeadRole);
        Assert.Contains("purchasing.orders.view", permissions);
        Assert.Contains("purchasing.orders.submit", permissions);
        Assert.Contains("purchasing.orders.approve_l1", permissions);
        Assert.Contains("purchasing.orders.reject", permissions);
        Assert.DoesNotContain("purchasing.orders.approve_l2", permissions);
        Assert.DoesNotContain("purchasing.orders.approve", permissions);
    }

    [Theory]
    [InlineData(RolePermissionTemplates.DepartmentManagerRole)]
    [InlineData(RolePermissionTemplates.BodRole)]
    [InlineData(RolePermissionTemplates.ProcurementBossRole)]
    public void Po_l2_approver_roles_have_approve_l2_reject_and_view(string roleName)
    {
        var permissions = RolePermissionTemplates.ForIdentityRole(roleName);
        Assert.Contains("purchasing.orders.view", permissions);
        Assert.Contains("purchasing.orders.approve_l2", permissions);
        Assert.Contains("purchasing.orders.reject", permissions);
    }

    [Fact]
    public void WmsImportsCancelPending_is_in_catalog_and_assigned_to_procurement_roles()
    {
        Assert.True(PermissionCatalog.IsValid("wms.imports.cancel_pending"));

        var procurement = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementRole);
        var procurementLead = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementLeadRole);
        var warehouse = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.WarehouseRole);
        var pm = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.PmRole);

        Assert.Contains("wms.imports.cancel_pending", procurement);
        Assert.Contains("wms.imports.cancel_pending", procurementLead);
        Assert.DoesNotContain("wms.imports.cancel_pending", warehouse);
        Assert.DoesNotContain("wms.imports.cancel_pending", pm);
    }

    [Fact]
    public void PriceBookTabPermissions_are_in_catalog_and_assigned_to_roles_with_pricebook_view()
    {
        string[] tabPermissions =
        [
            "purchasing.pricebook.items.view",
            "purchasing.pricebook.matrix.view",
            "purchasing.pricebook.groups.view",
            "purchasing.pricebook.estimates.view",
            "purchasing.pricebook.margins.view",
        ];

        foreach (var perm in tabPermissions)
        {
            Assert.True(PermissionCatalog.IsValid(perm), $"Permission '{perm}' is not defined in PermissionCatalog");
        }

        foreach (var (roleName, permissions) in RolePermissionTemplates.ByIdentityRoleName)
        {
            var permSet = permissions.ToHashSet(StringComparer.Ordinal);

            if (permSet.Contains("purchasing.pricebook.view"))
            {
                foreach (var perm in tabPermissions)
                {
                    Assert.Equal(1, permissions.Count(p => p == perm));
                }
            }
            else
            {
                foreach (var perm in tabPermissions)
                {
                    Assert.DoesNotContain(perm, permSet);
                }
            }
        }
    }

    [Fact]
    public void Legacy_purchase_order_approve_permission_is_not_in_catalog()
    {
        Assert.DoesNotContain("purchasing.orders.approve", PermissionCatalog.All);
    }

    [Fact]
    public void AccountantRole_has_import_invoice_and_report_export_while_WarehouseRole_does_not_have_invoice_or_prices()
    {
        Assert.True(PermissionCatalog.IsValid("wms.imports.invoice"));
        Assert.True(PermissionCatalog.IsValid("wms.imports.invoice_confirm"));
        Assert.True(PermissionCatalog.IsValid("wms.reports.export"));

        var accountant = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AccountantRole);
        Assert.Contains("wms.imports.invoice", accountant);
        Assert.Contains("wms.imports.invoice_confirm", accountant);
        Assert.Contains("wms.reports.export", accountant);
        Assert.Contains("wms.prices.view", accountant);
        Assert.Contains("purchasing.payments.pay", accountant);
        Assert.Contains("wms.warehouse_projects.operate_all", accountant);

        var warehouse = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.WarehouseRole);
        Assert.DoesNotContain("wms.imports.invoice", warehouse);
        Assert.DoesNotContain("wms.imports.invoice_confirm", warehouse);
        Assert.DoesNotContain("wms.prices.view", warehouse);
        Assert.DoesNotContain("wms.warehouse_projects.operate_all", warehouse);
        Assert.DoesNotContain("wms.services.delete", warehouse);
        Assert.DoesNotContain("wms.suppliers.delete", warehouse);
        Assert.DoesNotContain("wms.categories.delete", warehouse);
        Assert.DoesNotContain("wms.material_units.delete", warehouse);
        Assert.DoesNotContain("wms.material_origins.delete", warehouse);

        var pm = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.PmRole);
        Assert.Contains("wms.warehouse_projects.operate_all", pm);
        Assert.Contains("purchasing.plans.view", pm);
        Assert.Contains("purchasing.orders.view", pm);
        Assert.Contains("purchasing.estimates.approve_l1", pm);
        Assert.Contains("wms.stocktakes.approve", pm);

        var procurement = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementRole);
        Assert.Contains("wms.warehouse_projects.operate_all", procurement);
        Assert.DoesNotContain("purchasing.payments.pay", procurement);
        Assert.DoesNotContain("purchasing.orders.unapprove", procurement);
        Assert.DoesNotContain("purchasing.settings.update", procurement);
        Assert.DoesNotContain("wms.services.delete", procurement);

        Assert.Contains("wms.warehouse_projects.operate_all", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProjectRole));
        Assert.DoesNotContain("wms.warehouse_projects.operate_all", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProductionRole));

        var admin = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AdminRole);
        Assert.Contains("wms.imports.invoice", admin);
        Assert.Contains("wms.imports.invoice_confirm", admin);
    }
}
