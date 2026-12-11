using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Tests.Wms;

public class VoucherWorkflowTests : IDisposable
{
    private readonly WmsVoucherTestContext _ctx = new();

    [Fact]
    public async Task Import_pending_then_approve_moves_stock_to_project()
    {
        var created = await _ctx.Imports.CreateAsync(NewPendingImport(25m));
        Assert.Equal("pending", created.Status);

        await _ctx.SeedImportApprovalEvidenceAsync(created.Id);
        var approved = await _ctx.Imports.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);

        var projectInventory = await _ctx.Db.ProjectInventories
            .SingleAsync(p => p.ProjectCode == "DA-TEST" && p.MaterialCode == "MAT-001");
        Assert.Equal(25m, projectInventory.ActualImportQty);
        Assert.Equal(0m, projectInventory.PlannedImportQty);
    }

    [Fact]
    public async Task Export_pending_then_approve_reduces_project_stock()
    {
        _ctx.SeedProjectStock("MAT-001", 40m);

        var created = await _ctx.Exports.CreateAsync(NewPendingExport(15m));
        Assert.Equal("pending", created.Status);

        var approved = await _ctx.Exports.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);

        var projectInventory = await _ctx.Db.ProjectInventories
            .SingleAsync(p => p.ProjectCode == "DA-TEST" && p.MaterialCode == "MAT-001");
        Assert.Equal(40m, projectInventory.ActualImportQty);
        Assert.Equal(15m, projectInventory.ActualExportQty);
    }

    [Fact]
    public async Task ExportReturn_pending_then_approve_restores_project_stock()
    {
        _ctx.SeedProjectStock("MAT-001", 40m);

        var export = await _ctx.Exports.CreateAsync(NewPendingExport(15m));
        await _ctx.Exports.ApproveAsync(export.Id);

        var created = await _ctx.ExportReturns.CreateAsync(NewPendingExportReturn(export.Id, 15m));
        Assert.Equal("pending", created.Status);

        var approved = await _ctx.ExportReturns.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);

        var projectInventory = await _ctx.Db.ProjectInventories
            .SingleAsync(p => p.ProjectCode == "DA-TEST" && p.MaterialCode == "MAT-001");
        Assert.Equal(40m, projectInventory.ActualImportQty);
        Assert.Equal(0m, projectInventory.ActualExportQty);
    }

    [Fact]
    public async Task ExportReturn_allows_partial_return_qty()
    {
        _ctx.SeedProjectStock("MAT-001", 20m);
        var export = await _ctx.Exports.CreateAsync(NewPendingExport(10m));
        await _ctx.Exports.ApproveAsync(export.Id);

        var created = await _ctx.ExportReturns.CreateAsync(NewPendingExportReturn(export.Id, 7m));
        Assert.Equal("pending", created.Status);
        Assert.Single(created.Items);
        Assert.Equal(7m, created.Items[0].Qty);
    }

    [Fact]
    public async Task ExportReturn_rejects_when_qty_exceeds_remaining()
    {
        _ctx.SeedProjectStock("MAT-001", 20m);
        var export = await _ctx.Exports.CreateAsync(NewPendingExport(10m));
        await _ctx.Exports.ApproveAsync(export.Id);

        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _ctx.ExportReturns.CreateAsync(NewPendingExportReturn(export.Id, 11m)));
    }

    private static CreateExportReturnDto NewPendingExportReturn(string sourceExportId, decimal qty) =>
        new(
            VoucherCode: "",
            Date: "01/07/2026",
            SourceExportId: sourceExportId,
            Items: [WmsVoucherTestContext.ExportReturnLine(qty)],
            Status: "pending",
            CreatedBy: "PM Test",
            Note: "",
            Project: "DA-TEST");

    [Fact]
    public async Task Transfer_project_return_pending_then_approve_moves_to_general()
    {
        _ctx.SeedProjectStock("MAT-001", 30m);

        var created = await _ctx.Transfers.CreateAsync(NewPendingProjectReturn(10m));
        Assert.Equal("pending", created.Status);

        var approved = await _ctx.Transfers.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);

        var projectInventory = await _ctx.Db.ProjectInventories
            .SingleAsync(p => p.ProjectCode == "DA-TEST" && p.MaterialCode == "MAT-001");
        Assert.Equal(10m, projectInventory.ActualExportQty);

        var generalQty = await _ctx.Db.WarehouseInventories
            .Where(i => i.WarehouseId == WmsWarehouseIds.General && i.MaterialCode == "MAT-001")
            .Select(i => i.Qty)
            .SingleAsync();
        Assert.Equal(90m, generalQty);
    }

    [Fact]
    public async Task DirectFromGeneral_approve_deducts_central_stock()
    {
        var created = await _ctx.Imports.CreateAsync(NewPendingImport(10m) with
        {
            IsDirectProcurement = true,
            IssueFromGeneralWarehouse = true,
            WarehouseId = "",
        });
        Assert.Equal(WmsWarehouseIds.General, created.WarehouseId);
        Assert.True(created.IssueFromGeneralWarehouse);

        await _ctx.SeedImportApprovalEvidenceAsync(created.Id);
        var approved = await _ctx.Imports.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved!.Status);

        var generalQty = await _ctx.Db.WarehouseInventories
            .Where(i => i.WarehouseId == WmsWarehouseIds.General && i.MaterialCode == "MAT-001")
            .Select(i => i.Qty)
            .SingleAsync();
        Assert.Equal(70m, generalQty);

        var projectInventory = await _ctx.Db.ProjectInventories
            .SingleAsync(p => p.ProjectCode == "DA-TEST" && p.MaterialCode == "MAT-001");
        Assert.Equal(0m, projectInventory.ActualImportQty - projectInventory.ActualExportQty);
    }

    [Fact]
    public async Task Import_approve_rejects_when_not_pending()
    {
        var created = await _ctx.Imports.CreateAsync(NewPendingImport(5m) with { Status = "draft" });
        await Assert.ThrowsAsync<DomainRuleException>(() => _ctx.Imports.ApproveAsync(created.Id));
    }

    [Fact]
    public async Task Export_create_blocked_when_project_stocktake_frozen()
    {
        _ctx.SeedFrozenStocktake();

        var ex = await Assert.ThrowsAsync<StocktakeFreezeConflictException>(() =>
            _ctx.Exports.CreateAsync(NewPendingExport(5m)));

        Assert.Contains("đóng băng kiểm kê", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("KK-TEST-FROZEN", ex.Message);
    }

    [Fact]
    public async Task Import_create_blocked_when_project_stocktake_frozen()
    {
        _ctx.SeedFrozenStocktake();

        var ex = await Assert.ThrowsAsync<StocktakeFreezeConflictException>(() =>
            _ctx.Imports.CreateAsync(NewPendingImport(5m)));

        Assert.Contains("đóng băng kiểm kê", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Import_approve_without_evidence_fails_for_regular_role_without_permission()
    {
        var created = await _ctx.Imports.CreateAsync(NewPendingImport(10m));

        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _ctx.Imports.ApproveAsync(created.Id));
    }

    [Fact]
    public async Task Import_approve_without_evidence_succeeds_when_user_has_import_bypass_permission()
    {
        var created = await _ctx.Imports.CreateAsync(NewPendingImport(10m));
        _ctx.CurrentUser.Permissions = ["wms.imports.approve_without_evidence"];

        var approved = await _ctx.Imports.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);
    }

    [Fact]
    public async Task Direct_export_approve_without_evidence_succeeds_when_user_has_export_bypass_permission()
    {
        var createdImport = await _ctx.Imports.CreateAsync(NewPendingImport(10m) with
        {
            IsDirectProcurement = true,
        });
        var linkedExport = await _ctx.Db.WarehouseTransactions
            .FirstAsync(t => t.TransactionType == NamViet.ERP.Modules.Warehouse.Domain.Enums.TransactionType.Export
                && t.LinkedTicketCode == createdImport.VoucherCode);

        _ctx.CurrentUser.Permissions = ["wms.exports.approve_without_evidence"];

        var approvedExport = await _ctx.Exports.ApproveAsync(linkedExport.TicketCode);
        Assert.NotNull(approvedExport);
        Assert.Equal("approved", approvedExport.Status);
    }

    [Fact]
    public async Task Import_approve_without_evidence_succeeds_for_admin_role()
    {
        var created = await _ctx.Imports.CreateAsync(NewPendingImport(10m));
        _ctx.CurrentUser.Roles = [RolePermissionTemplates.AdminRole];

        var approved = await _ctx.Imports.ApproveAsync(created.Id);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);
    }

    [Fact]
    public async Task Import_approve_over_budget_succeeds_for_storekeeper_without_price_permission()
    {
        var project = await _ctx.Db.Projects.SingleAsync(p => p.ProjectCode == "DA-TEST");
        project.MaterialBudget = 1_000m;
        await _ctx.Db.SaveChangesAsync();

        var imports = _ctx.CreateImportServiceWithRealBudget();
        var created = await imports.CreateAsync(NewPendingImport(10m)); // 10 * 1000 = 10,000 > 1,000
        await _ctx.SeedImportApprovalEvidenceAsync(created.Id);

        _ctx.CurrentUser.Roles = ["Warehouse_Keeper"];
        _ctx.CurrentUser.Permissions = [];

        var approved = await imports.ApproveAsync(created.Id, new ApproveImportRequest(ConfirmOverBudget: false));
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);
    }

    [Fact]
    public async Task Import_approve_over_budget_throws_for_user_with_price_permission_when_unconfirmed()
    {
        var project = await _ctx.Db.Projects.SingleAsync(p => p.ProjectCode == "DA-TEST");
        project.MaterialBudget = 1_000m;
        await _ctx.Db.SaveChangesAsync();

        var imports = _ctx.CreateImportServiceWithRealBudget();
        var created = await imports.CreateAsync(NewPendingImport(10m)); // 10 * 1000 = 10,000 > 1,000
        await _ctx.SeedImportApprovalEvidenceAsync(created.Id);

        _ctx.CurrentUser.Roles = ["Procurement_Staff"];
        _ctx.CurrentUser.Permissions = ["wms.prices.view"];

        await Assert.ThrowsAsync<ImportBudgetExceededException>(() =>
            imports.ApproveAsync(created.Id, new ApproveImportRequest(ConfirmOverBudget: false)));
    }

    private static CreateImportDto NewPendingImport(decimal qty) =>
        new(
            VoucherCode: "",
            Date: "01/07/2026",
            Supplier: "NCC Test",
            ReferenceCode: "REF-001",
            TotalValue: qty * 1000m,
            Status: "pending",
            WarehouseApproval: "pending",
            ApprovedBy: "",
            WarehouseKeeper: "Keeper",
            Items: [WmsVoucherTestContext.ImportLine(qty)],
            CreatedBy: "PM Test",
            Note: "",
            WarehouseId: WmsWarehouseIds.General,
            IsDirectProcurement: false,
            Project: "DA-TEST");

    private static CreateExportDto NewPendingExport(decimal qty) =>
        new(
            VoucherCode: "",
            Date: "01/07/2026",
            SoCode: "SO-001",
            Customer: "Khách test",
            WarehouseId: WmsWarehouseIds.General,
            Items: [WmsVoucherTestContext.ExportLine(qty)],
            Status: "pending",
            CreatedBy: "PM Test",
            Note: "",
            Project: "DA-TEST");

    private static CreateTransferDto NewPendingProjectReturn(decimal qty) =>
        new(
            VoucherCode: "",
            Date: "01/07/2026",
            FromWarehouseId: WmsWarehouseIds.General,
            ToWarehouseId: WmsWarehouseIds.General,
            Items: [WmsVoucherTestContext.TransferLine(qty)],
            Status: "pending",
            CreatedBy: "PM Test",
            Note: "",
            Project: "DA-TEST",
            ToProject: null);

    public void Dispose()
    {
        _ctx.Dispose();
        GC.SuppressFinalize(this);
    }
}
