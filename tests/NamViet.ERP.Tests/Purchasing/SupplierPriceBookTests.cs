using System.Reflection;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class SupplierPriceBookTests
{
    private static WarehouseDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"SupplierPriceBookTests_{Guid.NewGuid()}")
            .Options;
        return new WarehouseDbContext(options);
    }

    private static async Task<(Material Material, Supplier Supplier)> SeedMasterDataAsync(WarehouseDbContext db)
    {
        var cat = new MaterialCategory { Id = 1, Code = "CAT-01", Name = "Thép ống", Level = 1 };
        db.MaterialCategories.Add(cat);

        var mat = new Material
        {
            MaterialCode = "VT-001",
            MaterialName = "Thép ống mạ kẽm DN50",
            CategoryId = 1,
            Unit = "Cây",
            IsActive = true,
        };
        db.Materials.Add(mat);

        var sup = new Supplier
        {
            Id = 10,
            SupplierCode = "NCC-001",
            SupplierName = "Công ty TNHH Thép Hòa Phát",
        };
        db.Suppliers.Add(sup);

        await db.SaveChangesAsync();
        return (mat, sup);
    }

    [Fact]
    public async Task Approve_SupersedesPreviousActiveEntry_AndClosesValidTo()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var creator = new StubCurrentUser(Guid.NewGuid(), "Nguyễn Văn A", ["purchasing.supplier_price_book.create"]);
        var approver = new StubCurrentUser(Guid.NewGuid(), "Trưởng Phòng", ["purchasing.supplier_price_book.approve"]);

        var createSvc = new SupplierPriceBookService(db, creator);
        var approveSvc = new SupplierPriceBookService(db, approver);

        var first = await createSvc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: 12.5m,
            UnitPrice: 400_000m,
            ValidFrom: new DateOnly(2026, 1, 1),
            ValidTo: null));

        Assert.Equal(SupplierPriceStatuses.Pending, first.Status);
        var firstApproved = await approveSvc.ApproveAsync(first.Id);
        Assert.Equal(SupplierPriceStatuses.Active, firstApproved.Status);

        var second = await createSvc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: 12.5m,
            UnitPrice: 440_000m,
            ValidFrom: new DateOnly(2026, 6, 1),
            ValidTo: null));

        var secondApproved = await approveSvc.ApproveAsync(second.Id);
        Assert.Equal(SupplierPriceStatuses.Active, secondApproved.Status);
        Assert.Equal(approver.Id, secondApproved.ApprovedById);

        var firstReloaded = await db.SupplierPriceEntries.AsNoTracking().FirstAsync(x => x.Id == first.Id);
        Assert.Equal(SupplierPriceStatuses.Superseded, firstReloaded.Status);
        Assert.Equal(new DateOnly(2026, 5, 31), firstReloaded.ValidTo);
    }

    [Fact]
    public async Task Create_WithOver30PercentDeviation_RequiresReason()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var approver = new StubCurrentUser(Guid.NewGuid(), "BOD", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, approver);

        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: null,
            UnitPrice: 100_000m,
            ValidFrom: new DateOnly(2026, 1, 1),
            AutoApprove: true));

        // 135,000 is +35% > 30% -> should throw without reason
        await Assert.ThrowsAsync<DomainRuleException>(() => svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: null,
            UnitPrice: 135_000m,
            ValidFrom: new DateOnly(2026, 2, 1))));

        // With PriceDeviationReason -> succeeds
        var created = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: null,
            UnitPrice: 135_000m,
            ValidFrom: new DateOnly(2026, 2, 1),
            PriceDeviationReason: "Giá thép thế giới tăng mạnh quý 1"));

        Assert.Equal(SupplierPriceStatuses.Pending, created.Status);
        Assert.Equal("Giá thép thế giới tăng mạnh quý 1", created.PriceDeviationReason);
    }

    [Fact]
    public async Task Suggest_ReturnsOnlyActiveEntriesWithinDateRange()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Admin", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        // Active in range
        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: null,
            UnitPrice: 200_000m,
            ValidFrom: new DateOnly(2026, 1, 1),
            ValidTo: new DateOnly(2026, 12, 31),
            AutoApprove: true));

        // Pending (should not appear)
        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: null,
            UnitPrice: 180_000m,
            ValidFrom: new DateOnly(2026, 1, 1),
            AutoApprove: false));

        // Rejected (should not appear)
        var toReject = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: null,
            UnitPrice: 190_000m,
            ValidFrom: new DateOnly(2026, 1, 1),
            AutoApprove: false));
        await svc.RejectAsync(toReject.Id, new RejectSupplierPriceEntryRequest("Sai đơn giá"));

        var inRange = await svc.SuggestAsync(mat.MaterialCode, sup.Id, new DateOnly(2026, 6, 15));
        Assert.Single(inRange);
        Assert.Equal(200_000m, inRange[0].UnitPrice);
        Assert.Equal(SupplierPriceStatuses.Active, inRange[0].Status);

        var outOfRange = await svc.SuggestAsync(mat.MaterialCode, sup.Id, new DateOnly(2027, 1, 1));
        Assert.Empty(outOfRange);
    }

    [Fact]
    public async Task Delete_AllowsPendingAndRejected_BlocksActiveAndSuperseded()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Admin", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        var pending = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 100_000m, ValidFrom: new DateOnly(2026, 1, 1)));
        await svc.DeleteAsync(pending.Id);
        Assert.Null(await db.SupplierPriceEntries.FirstOrDefaultAsync(x => x.Id == pending.Id));

        var rejected = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 100_000m, ValidFrom: new DateOnly(2026, 1, 1)));
        await svc.RejectAsync(rejected.Id, new RejectSupplierPriceEntryRequest("Không đạt"));
        await svc.DeleteAsync(rejected.Id);
        Assert.Null(await db.SupplierPriceEntries.FirstOrDefaultAsync(x => x.Id == rejected.Id));

        var active = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 100_000m, ValidFrom: new DateOnly(2026, 1, 1), AutoApprove: true));
        await Assert.ThrowsAsync<DomainRuleException>(() => svc.DeleteAsync(active.Id));
    }

    [Fact]
    public async Task ExcelPreviewAndCommit_ValidatesFlagsDeviationAndIsIdempotent()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Cung ứng", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        // Seed active price = 100,000
        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 100_000m, ValidFrom: new DateOnly(2026, 1, 1), AutoApprove: true));

        // Build template & verify it's valid xlsx
        var templateBytes = svc.BuildImportTemplate();
        Assert.True(templateBytes.Length > 0);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("BangGiaNCC");
        ws.Cell(1, 1).Value = "Mã vật tư (*)";
        ws.Cell(1, 2).Value = "Mã NCC";
        ws.Cell(1, 3).Value = "ĐVT";
        ws.Cell(1, 5).Value = "Đơn giá (*)";
        ws.Cell(1, 11).Value = "Hiệu lực từ";

        // Row 2: valid with +50% deviation warning
        ws.Cell(2, 1).Value = mat.MaterialCode;
        ws.Cell(2, 2).Value = sup.SupplierCode;
        ws.Cell(2, 3).Value = "Cây";
        ws.Cell(2, 5).Value = 150_000m;
        ws.Cell(2, 11).Value = "2026-03-01";

        // Row 3: invalid material
        ws.Cell(3, 1).Value = "VT-UNKNOWN";
        ws.Cell(3, 2).Value = sup.SupplierCode;
        ws.Cell(3, 5).Value = 100_000m;
        ws.Cell(3, 11).Value = "2026-03-01";

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var preview = await svc.PreviewImportAsync(ms);
        Assert.Equal(2, preview.TotalRows);
        Assert.Equal(1, preview.ValidRows);
        Assert.Equal(1, preview.ErrorRows);
        Assert.Equal(1, preview.WarningRows);
        Assert.True(preview.Rows[0].IsValid);
        Assert.True(preview.Rows[0].HasPriceDeviationWarning);
        Assert.Equal(50.0m, preview.Rows[0].DeviationPct);
        Assert.False(preview.Rows[1].IsValid);

        var commitReq = new SupplierPriceImportCommitRequest([
            new SupplierPriceImportCommitRowRequest(
                mat.MaterialCode, sup.Id, "Cây", null, 150_000m, "VND", false, null, null, null,
                new DateOnly(2026, 3, 1), null, "Import test", "Điều chỉnh theo thị trường")
        ]);

        var firstCommit = await svc.CommitImportAsync(commitReq);
        Assert.Equal(1, firstCommit.InsertedCount);
        Assert.Equal(0, firstCommit.SkippedCount);
        Assert.Equal(SupplierPriceStatuses.Pending, firstCommit.InsertedItems[0].Status);
        Assert.Equal(SupplierPriceSources.Import, firstCommit.InsertedItems[0].Source);

        // Second commit with same payload -> idempotent skip
        var secondCommit = await svc.CommitImportAsync(commitReq);
        Assert.Equal(0, secondCommit.InsertedCount);
        Assert.Equal(1, secondCommit.SkippedCount);
    }

    [Fact]
    public async Task MaterialCodeRename_UpdatesSupplierPriceEntriesMaterialCode()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Admin", ["purchasing.supplier_price_book.create"]);
        var svc = new SupplierPriceBookService(db, user);

        var entry = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 120_000m, ValidFrom: new DateOnly(2026, 1, 1)));

        var renameSvc = new MaterialCodeRenameService(db);
        await renameSvc.RenameAndUpdateAsync(mat, "VT-001-NEW", new MaterialUpdateFields(
            mat.MaterialName, mat.CategoryId, mat.Unit, mat.Origin, mat.ImageUrl,
            mat.TechnicalSpec, mat.GeneralTechnicalSpec, mat.QualityStandard,
            mat.CeilingPrice, mat.AbcClass, mat.IsConsumable, DateTime.UtcNow));

        var reloaded = await db.SupplierPriceEntries.AsNoTracking().FirstAsync(x => x.Id == entry.Id);
        Assert.Equal("VT-001-NEW", reloaded.MaterialCode);
    }

    [Fact]
    public void Permissions_And_ControllerRoutes_AreConfiguredCorrectly()
    {
        Assert.True(PermissionCatalog.IsValid("purchasing.supplier_price_book.view"));
        Assert.True(PermissionCatalog.IsValid("purchasing.supplier_price_book.create"));
        Assert.True(PermissionCatalog.IsValid("purchasing.supplier_price_book.approve"));

        foreach (var role in new[] { RolePermissionTemplates.ProcurementRole, RolePermissionTemplates.ProcurementLeadRole, RolePermissionTemplates.ProjectRole })
        {
            var perms = RolePermissionTemplates.ForIdentityRole(role);
            Assert.Contains("purchasing.supplier_price_book.view", perms);
            Assert.Contains("purchasing.supplier_price_book.create", perms);
            Assert.DoesNotContain("purchasing.supplier_price_book.approve", perms);
        }

        foreach (var role in new[] { RolePermissionTemplates.DepartmentManagerRole, RolePermissionTemplates.AdminRole })
        {
            var perms = RolePermissionTemplates.ForIdentityRole(role);
            Assert.Contains("purchasing.supplier_price_book.view", perms);
            Assert.Contains("purchasing.supplier_price_book.create", perms);
            Assert.Contains("purchasing.supplier_price_book.approve", perms);
        }

        var bodPerms = RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.BodRole);
        Assert.Contains("purchasing.supplier_price_book.view", bodPerms);
        Assert.DoesNotContain("purchasing.supplier_price_book.create", bodPerms);
        Assert.Contains("purchasing.supplier_price_book.approve", bodPerms);

        var route = typeof(SupplierPriceBookController).GetCustomAttribute<RouteAttribute>();
        Assert.NotNull(route);
        Assert.Equal("api/suppliers/price-book", route.Template);

        var updatePerm = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.Update))?
            .GetCustomAttribute<RequirePermissionAttribute>();
        Assert.Equal("purchasing.supplier_price_book.create", updatePerm?.Permission);

        var deactivatePerm = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.Deactivate))?
            .GetCustomAttribute<RequirePermissionAttribute>();
        Assert.Equal("purchasing.supplier_price_book.approve", deactivatePerm?.Permission);

        var exportPerm = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.Export))?
            .GetCustomAttribute<RequirePermissionAttribute>();
        Assert.Equal("purchasing.supplier_price_book.view", exportPerm?.Permission);

        var getSettingsPerm = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.GetSettings))?
            .GetCustomAttribute<RequirePermissionAttribute>();
        Assert.Equal("purchasing.supplier_price_book.view", getSettingsPerm?.Permission);

        var updateSettingsPerm = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.UpdateSettings))?
            .GetCustomAttribute<RequirePermissionAttribute>();
        Assert.Equal("purchasing.supplier_price_book.approve", updateSettingsPerm?.Permission);
    }

    [Fact]
    public async Task Update_PendingAllowsAllFields_ActiveAllowsOnlyExtendAndNote_OthersThrowConflict()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var sup2 = new Supplier { Id = 20, SupplierCode = "NCC-002", SupplierName = "Công ty TNHH Thép Miền Nam" };
        db.Suppliers.Add(sup2);
        await db.SaveChangesAsync();

        var user = new StubCurrentUser(Guid.NewGuid(), "Admin", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        // 1. Pending entry: all fields can be updated
        var pending = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", 12m, 100_000m, ValidFrom: new DateOnly(2026, 1, 1)));

        var updatedPending = await svc.UpdateAsync(pending.Id, new UpdateSupplierPriceEntryRequest(
            SupplierId: sup2.Id,
            Unit: "Kg",
            KgPerUnit: 1m,
            UnitPrice: 120_000m,
            Currency: "USD",
            MinQty: 50m,
            LeadTimeDays: 5,
            ValidFrom: new DateOnly(2026, 2, 1),
            ValidTo: new DateOnly(2026, 12, 31),
            Note: "Cập nhật báo giá",
            PriceDeviationReason: null));

        Assert.Equal(sup2.Id, updatedPending.SupplierId);
        Assert.Equal(sup2.SupplierName, updatedPending.SupplierName);
        Assert.Equal("Kg", updatedPending.Unit);
        Assert.Equal(120_000m, updatedPending.UnitPrice);
        Assert.Equal("USD", updatedPending.Currency);
        Assert.Equal(50m, updatedPending.MinQty);
        Assert.Equal(5, updatedPending.LeadTimeDays);
        Assert.Equal(new DateOnly(2026, 2, 1), updatedPending.ValidFrom);
        Assert.Equal(new DateOnly(2026, 12, 31), updatedPending.ValidTo);

        // 2. Active entry: only ValidTo, MinQty, LeadTimeDays, Note can change
        var active = await svc.ApproveAsync(pending.Id);
        await Assert.ThrowsAsync<DomainRuleException>(() => svc.UpdateAsync(active.Id, new UpdateSupplierPriceEntryRequest(
            SupplierId: sup2.Id,
            Unit: "Kg",
            KgPerUnit: 1m,
            UnitPrice: 130_000m, // changing UnitPrice must fail
            Currency: "USD",
            MinQty: 60m,
            LeadTimeDays: 3,
            ValidFrom: active.ValidFrom,
            ValidTo: new DateOnly(2027, 1, 31),
            Note: "Gia hạn",
            PriceDeviationReason: null)));

        var extendedActive = await svc.UpdateAsync(active.Id, new UpdateSupplierPriceEntryRequest(
            SupplierId: active.SupplierId,
            Unit: active.Unit,
            KgPerUnit: active.KgPerUnit,
            UnitPrice: active.UnitPrice,
            Currency: active.Currency,
            MinQty: 100m,
            LeadTimeDays: 3,
            ValidFrom: active.ValidFrom,
            ValidTo: new DateOnly(2027, 1, 31),
            Note: "Gia hạn thêm 1 tháng",
            PriceDeviationReason: null));

        Assert.Equal(new DateOnly(2027, 1, 31), extendedActive.ValidTo);
        Assert.Equal(100m, extendedActive.MinQty);
        Assert.Equal(3, extendedActive.LeadTimeDays);
        Assert.Equal("Gia hạn thêm 1 tháng", extendedActive.Note);

        // 3. Rejected / Expired -> PurchasingConflictException
        var toReject = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 110_000m, ValidFrom: new DateOnly(2026, 1, 1)));
        var rejected = await svc.RejectAsync(toReject.Id, new RejectSupplierPriceEntryRequest("Sai giá"));

        await Assert.ThrowsAsync<PurchasingConflictException>(() => svc.UpdateAsync(rejected.Id, new UpdateSupplierPriceEntryRequest(
            sup.Id, "Cây", null, 115_000m, "VND", null, null, new DateOnly(2026, 1, 1), null, null, null)));
    }

    [Fact]
    public async Task Deactivate_OnlyAllowsActive_SetsExpiredAndValidTo()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Approver", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        var pending = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 100_000m, ValidFrom: new DateOnly(2026, 1, 1)));

        await Assert.ThrowsAsync<PurchasingConflictException>(() => svc.DeactivateAsync(pending.Id));

        var active = await svc.ApproveAsync(pending.Id);
        var deactivated = await svc.DeactivateAsync(active.Id);

        Assert.Equal(SupplierPriceStatuses.Expired, deactivated.Status);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), deactivated.ValidTo);
    }

    [Fact]
    public async Task ExportExcel_ReturnsValidWorkbookWithFilteredRows()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Viewer", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", 12.5m, 250_000m, ValidFrom: new DateOnly(2026, 3, 1), AutoApprove: true));

        var rejected = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", 12.5m, 300_000m, ValidFrom: new DateOnly(2026, 3, 2)));
        await svc.RejectAsync(rejected.Id, new RejectSupplierPriceEntryRequest("Cao"));

        var bytes = await svc.ExportExcelAsync(sup.Id, null, null, SupplierPriceStatuses.Active, includeHistory: false);
        Assert.True(bytes.Length > 0);

        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheet("SoGiaNCC");
        Assert.Equal("Mã vật tư", ws.Cell(1, 2).GetString());
        Assert.Equal(mat.MaterialCode, ws.Cell(2, 2).GetString());
        Assert.Equal(250_000m, (decimal)ws.Cell(2, 7).GetDouble());
        Assert.Equal(2, ws.LastRowUsed()!.RowNumber());
    }

    [Fact]
    public async Task Settings_DefaultsInCode_ValidatesAndAppliesCustomThresholdToCreateUpdatePreview()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Approver", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        // Default settings without DB seed
        var defaults = await svc.GetSettingsAsync();
        Assert.Equal(30m, defaults.DeviationThresholdPercent);
        Assert.Equal(15, defaults.ExpiringSoonDays);
        Assert.True(defaults.RequireDeviationReason);
        Assert.False(defaults.BlockExpiredOnPo);
        Assert.Empty(db.WmsSettings);

        // Validation bounds
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            svc.UpdateSettingsAsync(new UpdateSupplierPriceBookSettingsRequest(0m, 15, true, false)));
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            svc.UpdateSettingsAsync(new UpdateSupplierPriceBookSettingsRequest(501m, 15, true, false)));
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            svc.UpdateSettingsAsync(new UpdateSupplierPriceBookSettingsRequest(30m, 0, true, false)));
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            svc.UpdateSettingsAsync(new UpdateSupplierPriceBookSettingsRequest(30m, 366, true, false)));

        // Custom threshold = 10%
        var updated = await svc.UpdateSettingsAsync(new UpdateSupplierPriceBookSettingsRequest(10m, 7, true, true));
        Assert.Equal(10m, updated.DeviationThresholdPercent);
        Assert.Equal(7, updated.ExpiringSoonDays);
        Assert.True(updated.BlockExpiredOnPo);

        // Seed active price = 100,000
        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 100_000m, ValidFrom: new DateOnly(2026, 1, 1), AutoApprove: true));

        // +15% exceeds custom 10% threshold -> CreateAsync throws without reason
        await Assert.ThrowsAsync<DomainRuleException>(() => svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 115_000m, ValidFrom: new DateOnly(2026, 2, 1))));

        // Create within threshold (105,000), then UpdateAsync to 115,000 without reason -> throws
        var pending = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 105_000m, ValidFrom: new DateOnly(2026, 2, 1)));
        await Assert.ThrowsAsync<DomainRuleException>(() => svc.UpdateAsync(pending.Id, new UpdateSupplierPriceEntryRequest(
            sup.Id, "Cây", null, 115_000m, "VND", null, null, new DateOnly(2026, 2, 1), null, null, null)));

        // PreviewImportAsync flags +15% against custom 10% threshold
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("BangGiaNCC");
        ws.Cell(1, 1).Value = "Mã vật tư";
        ws.Cell(2, 1).Value = mat.MaterialCode;
        ws.Cell(2, 2).Value = sup.SupplierCode;
        ws.Cell(2, 3).Value = "Cây";
        ws.Cell(2, 5).Value = 115_000m;
        ws.Cell(2, 11).Value = "2026-03-01";
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        var preview = await svc.PreviewImportAsync(ms);
        Assert.Equal(1, preview.WarningRows);
        Assert.True(preview.Rows[0].HasPriceDeviationWarning);
        Assert.Contains(">10%", preview.Rows[0].WarningMessage);

        // RequireDeviationReason = false allows creating +15% without reason
        await svc.UpdateSettingsAsync(new UpdateSupplierPriceBookSettingsRequest(10m, 7, false, true));
        var noReasonAllowed = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 115_000m, ValidFrom: new DateOnly(2026, 3, 1)));
        Assert.Equal(115_000m, noReasonAllowed.UnitPrice);
    }

    [Fact]
    public async Task GetLatestPurchase_PicksMostRecentAcrossPoAndPlan_AndPrefersPoOnTie()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var sup2 = new Supplier
        {
            Id = 20,
            SupplierCode = "NCC-002",
            SupplierName = "Công ty CP Thép Việt Đức",
        };
        db.Suppliers.Add(sup2);
        await db.SaveChangesAsync();

        var user = new StubCurrentUser(Guid.NewGuid(), "Viewer", ["purchasing.supplier_price_book.view"]);
        var svc = new SupplierPriceBookService(db, user);

        // No history -> Found = false
        var empty = await svc.GetLatestPurchaseAsync(mat.MaterialCode, null);
        Assert.False(empty.Found);
        Assert.Null(empty.UnitPrice);

        // Add Draft plan (must be ignored) and Approved plan from 2026-04-10 for sup2
        db.PurchasePlans.AddRange(
            new PurchasePlan { Code = "KHMH-DRAFT", Status = PurchasePlanStatuses.Draft },
            new PurchasePlan { Code = "KHMH-001", Status = PurchasePlanStatuses.Approved });
        db.PurchasePlanLines.AddRange(
            new PurchasePlanLine
            {
                PlanCode = "KHMH-DRAFT",
                LineNo = 1,
                MaterialCode = mat.MaterialCode,
                ProductName = mat.MaterialName,
                Unit = "Cây",
                Quantity = 5,
                PurchaseUnitPrice = 999_000m,
                PurchaseSupplierName = sup.SupplierName,
                OrderedDate = new DateOnly(2026, 12, 1),
            },
            new PurchasePlanLine
            {
                PlanCode = "KHMH-001",
                LineNo = 1,
                MaterialCode = mat.MaterialCode,
                ProductName = mat.MaterialName,
                Unit = "Cây",
                Quantity = 10,
                PurchaseKgPerUnit = 12.8m,
                PurchaseUnitPrice = 425_000m,
                PurchaseSupplierName = sup2.SupplierName,
                OrderedDate = new DateOnly(2026, 4, 10),
            });

        // Add PO for sup on 2026-04-10 (tie with plan date)
        db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-2026-001",
            PlanCode = "KHMH-001",
            SupplierId = sup.Id,
            SupplierNameSnapshot = sup.SupplierName,
            OrderDate = new DateOnly(2026, 4, 10),
        });
        db.PurchaseOrderItems.Add(new PurchaseOrderItem
        {
            PoCode = "PO-2026-001",
            MaterialCode = mat.MaterialCode,
            Sku = mat.MaterialCode,
            Name = mat.MaterialName,
            Unit = "Cây",
            KgPerUnit = 12.5m,
            PoPrice = 410_000m,
            Ordered = 20,
        });
        await db.SaveChangesAsync();

        // Tie on 2026-04-10 -> prefers PO
        var tieResult = await svc.GetLatestPurchaseAsync(mat.MaterialCode, null);
        Assert.True(tieResult.Found);
        Assert.Equal("po", tieResult.SourceKind);
        Assert.Equal("PO-2026-001", tieResult.ReferenceCode);
        Assert.Equal(410_000m, tieResult.UnitPrice);
        Assert.Equal(sup.Id, tieResult.SupplierId);
        Assert.Equal(12.5m, tieResult.KgPerUnit);
        Assert.Equal(new DateOnly(2026, 4, 10), tieResult.PurchaseDate);

        // Filtered by sup2 -> returns Plan
        var sup2Result = await svc.GetLatestPurchaseAsync(mat.MaterialCode, sup2.Id);
        Assert.True(sup2Result.Found);
        Assert.Equal("plan", sup2Result.SourceKind);
        Assert.Equal("KHMH-001", sup2Result.ReferenceCode);
        Assert.Equal(425_000m, sup2Result.UnitPrice);
        Assert.Equal(sup2.Id, sup2Result.SupplierId);
        Assert.Equal(12.8m, sup2Result.KgPerUnit);

        // Add newer Closed plan on 2026-05-01 -> beats PO
        db.PurchasePlans.Add(new PurchasePlan { Code = "KHMH-002", Status = PurchasePlanStatuses.Closed });
        db.PurchasePlanLines.Add(new PurchasePlanLine
        {
            PlanCode = "KHMH-002",
            LineNo = 1,
            MaterialCode = mat.MaterialCode,
            ProductName = mat.MaterialName,
            Unit = "Cây",
            Quantity = 15,
            PurchaseKgPerUnit = 13.0m,
            PurchaseUnitPrice = 438_000m,
            SelectedSupplierName = sup2.SupplierName,
            ActualReceiptDate = new DateOnly(2026, 5, 1),
        });
        await db.SaveChangesAsync();

        var latestOverall = await svc.GetLatestPurchaseAsync(mat.MaterialCode, null);
        Assert.True(latestOverall.Found);
        Assert.Equal("plan", latestOverall.SourceKind);
        Assert.Equal("KHMH-002", latestOverall.ReferenceCode);
        Assert.Equal(438_000m, latestOverall.UnitPrice);
        Assert.Equal(sup2.Id, latestOverall.SupplierId);
        Assert.Equal(new DateOnly(2026, 5, 1), latestOverall.PurchaseDate);
    }

    [Fact]
    public void LatestPurchaseEndpoint_HasExpectedRouteAndPermissionAttribute()
    {
        var method = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.LatestPurchase));
        Assert.NotNull(method);

        var httpGet = method!.GetCustomAttribute<HttpGetAttribute>();
        Assert.NotNull(httpGet);
        Assert.Equal("latest-purchase", httpGet!.Template);

        var perm = method.GetCustomAttribute<RequirePermissionAttribute>();
        Assert.NotNull(perm);
        Assert.Equal("purchasing.supplier_price_book.view", perm!.Permission);
    }

    [Fact]
    public async Task ImageUrl_CanBeSetOnCreate_AndUpdatedOnPendingAndActive()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Approver", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        var created = await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            MaterialCode: mat.MaterialCode,
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: 12.5m,
            UnitPrice: 250_000m,
            ValidFrom: new DateOnly(2026, 4, 1),
            ImageUrl: "/api/suppliers/price-book/images/supplier-prices/VT-001_1.png"));

        Assert.Equal("/api/suppliers/price-book/images/supplier-prices/VT-001_1.png", created.ImageUrl);

        var updatedPending = await svc.UpdateAsync(created.Id, new UpdateSupplierPriceEntryRequest(
            SupplierId: sup.Id,
            Unit: "Cây",
            KgPerUnit: 12.5m,
            UnitPrice: 260_000m,
            Currency: "VND",
            MinQty: null,
            LeadTimeDays: null,
            ValidFrom: new DateOnly(2026, 4, 1),
            ValidTo: null,
            Note: "Cập nhật ảnh báo giá",
            PriceDeviationReason: null,
            ImageUrl: "/api/suppliers/price-book/images/supplier-prices/VT-001_2.png"));

        Assert.Equal("/api/suppliers/price-book/images/supplier-prices/VT-001_2.png", updatedPending.ImageUrl);

        var active = await svc.ApproveAsync(created.Id);
        var updatedActive = await svc.UpdateAsync(active.Id, new UpdateSupplierPriceEntryRequest(
            SupplierId: active.SupplierId,
            Unit: active.Unit,
            KgPerUnit: active.KgPerUnit,
            UnitPrice: active.UnitPrice,
            Currency: active.Currency,
            MinQty: null,
            LeadTimeDays: null,
            ValidFrom: active.ValidFrom,
            ValidTo: new DateOnly(2026, 12, 31),
            Note: "Gia hạn kèm ảnh mới",
            PriceDeviationReason: null,
            ImageUrl: "/api/suppliers/price-book/images/supplier-prices/VT-001_3.png"));

        Assert.Equal("/api/suppliers/price-book/images/supplier-prices/VT-001_3.png", updatedActive.ImageUrl);
        Assert.Equal(new DateOnly(2026, 12, 31), updatedActive.ValidTo);
    }

    [Fact]
    public async Task SimplifiedExcelTemplateAndExport_ExcludeMoqAndLeadTime_AndPreviewParsesTemplate()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var user = new StubCurrentUser(Guid.NewGuid(), "Cung ứng", [
            "purchasing.supplier_price_book.create",
            "purchasing.supplier_price_book.approve"
        ]);
        var svc = new SupplierPriceBookService(db, user);

        // 1. Template has 9 simplified columns, without MOQ / Lead time
        var templateBytes = svc.BuildImportTemplate();
        using var tplMs = new MemoryStream(templateBytes);
        using var tplWb = new XLWorkbook(tplMs);
        var tplWs = tplWb.Worksheet("BangGiaNCC");
        var tplHeaders = Enumerable.Range(1, tplWs.LastCellUsed()!.Address.ColumnNumber)
            .Select(c => tplWs.Cell(1, c).GetString())
            .ToList();

        Assert.Equal(9, tplHeaders.Count);
        Assert.DoesNotContain(tplHeaders, h => h.Contains("MOQ", StringComparison.OrdinalIgnoreCase) || h.Contains("tối thiểu", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(tplHeaders, h => h.Contains("Lead", StringComparison.OrdinalIgnoreCase) || h.Contains("Thời gian giao", StringComparison.OrdinalIgnoreCase));

        // 2. Preview parses the simplified template cleanly (including matching supplier by name)
        tplWs.Cell(2, 1).Value = mat.MaterialCode;
        tplWs.Cell(2, 2).Value = sup.SupplierName;
        tplWs.Cell(2, 3).Value = "Cây";
        tplWs.Cell(2, 4).Value = 12.5m;
        tplWs.Cell(2, 5).Value = 450_000m;
        tplWs.Cell(2, 6).Value = "2026-05-01";
        tplWs.Cell(2, 7).Value = "2026-12-31";
        tplWs.Cell(2, 8).Value = "Báo giá mẫu mới";
        tplWs.Cell(2, 9).Value = "";

        using var importMs = new MemoryStream();
        tplWb.SaveAs(importMs);
        importMs.Position = 0;

        var preview = await svc.PreviewImportAsync(importMs);
        Assert.Equal(1, preview.TotalRows);
        Assert.Equal(1, preview.ValidRows);
        Assert.Equal(sup.Id, preview.Rows[0].SupplierId);
        Assert.Equal(450_000m, preview.Rows[0].UnitPrice);
        Assert.Equal(new DateOnly(2026, 5, 1), preview.Rows[0].ValidFrom);
        Assert.Equal(new DateOnly(2026, 12, 31), preview.Rows[0].ValidTo);

        // 3. Export omits MOQ and Lead time columns
        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", 12.5m, 450_000m, ValidFrom: new DateOnly(2026, 5, 1), AutoApprove: true));
        var exportBytes = await svc.ExportExcelAsync(null, null, null, null, includeHistory: false);
        using var expMs = new MemoryStream(exportBytes);
        using var expWb = new XLWorkbook(expMs);
        var expWs = expWb.Worksheet("SoGiaNCC");
        var expHeaders = Enumerable.Range(1, expWs.LastCellUsed()!.Address.ColumnNumber)
            .Select(c => expWs.Cell(1, c).GetString())
            .ToList();

        Assert.Equal(19, expHeaders.Count);
        Assert.DoesNotContain(expHeaders, h => h.Contains("tối thiểu", StringComparison.OrdinalIgnoreCase) || h.Contains("MOQ", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(expHeaders, h => h.Contains("Thời gian giao", StringComparison.OrdinalIgnoreCase) || h.Contains("Lead", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ClearAll_RequiresAdmin_AndDeletesAllSupplierPriceEntries()
    {
        await using var db = CreateDb();
        var (mat, sup) = await SeedMasterDataAsync(db);
        var nonAdmin = new StubCurrentUser(Guid.NewGuid(), "Cung ứng", ["purchasing.supplier_price_book.approve"]);
        var admin = new StubCurrentUser(
            Guid.NewGuid(),
            "Admin",
            ["purchasing.supplier_price_book.create", "purchasing.supplier_price_book.approve"],
            [RolePermissionTemplates.AdminRole]);

        var svc = new SupplierPriceBookService(db, admin);
        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 100_000m, ValidFrom: new DateOnly(2026, 1, 1), AutoApprove: true));
        await svc.CreateAsync(new CreateSupplierPriceEntryRequest(
            mat.MaterialCode, sup.Id, "Cây", null, 110_000m, ValidFrom: new DateOnly(2026, 2, 1)));

        var nonAdminCtrl = new SupplierPriceBookController(svc, db, nonAdmin)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        Assert.IsType<ForbidResult>((await nonAdminCtrl.ClearAll()).Result);
        Assert.Equal(2, await db.SupplierPriceEntries.CountAsync());

        var adminCtrl = new SupplierPriceBookController(svc, db, admin)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var ok = Assert.IsType<OkObjectResult>((await adminCtrl.ClearAll()).Result);
        var dto = Assert.IsType<AdminClearResultDto>(ok.Value);
        Assert.Equal(2, dto.TotalProcessed);
        Assert.Equal(2, dto.HardDeletedCount);
        Assert.Empty(await db.SupplierPriceEntries.ToListAsync());

        var uploadMethod = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.UploadImage));
        Assert.Equal("purchasing.supplier_price_book.create", uploadMethod?.GetCustomAttribute<RequirePermissionAttribute>()?.Permission);

        var clearMethod = typeof(SupplierPriceBookController).GetMethod(nameof(SupplierPriceBookController.ClearAll));
        Assert.Equal("purchasing.supplier_price_book.approve", clearMethod?.GetCustomAttribute<RequirePermissionAttribute>()?.Permission);
    }

    private sealed class StubCurrentUser(
        Guid id,
        string name,
        IReadOnlyList<string> permissions,
        IReadOnlyList<string>? roles = null) : ICurrentUser
    {
        public Guid Id => id;
        public string Email => "test@namviet.vn";
        public string Name => name;
        public string EmployeeCode => "NV001";
        public int? EmployeeId => 1;
        public IReadOnlyList<string> Roles => roles ?? [];
        public IReadOnlyList<string> Permissions => permissions;
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) => permissions.Contains(permission, StringComparer.Ordinal);
    }
}
