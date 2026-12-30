using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Tests.Wms;

public sealed class Wave2MisaAndVoucherTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly InventoryDomainService _inventory;
    private readonly CapturingActivityEventWriter _activity = new();
    private readonly FakeCurrentUser _user = new()
    {
        Roles = [RolePermissionTemplates.AdminRole],
        Permissions = [.. PermissionCatalog.All],
    };
    private readonly ImportApplicationService _imports;
    private readonly ExportApplicationService _exports;
    private readonly WmsVoucherExcelExportService _excel = new();
    private readonly WmsReportService _reports;
    private readonly WmsNotificationService _notifications;

    public Wave2MisaAndVoucherTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"wave2-misa-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _inventory = new InventoryDomainService(_db);
        var freeze = new StocktakeFreezeGuard(_db);
        var storage = new FakeFileStorage();
        var poReceipt = new PurchaseOrderReceiptService(_db, new FakePurchaseWarrantyService());

        _imports = new ImportApplicationService(
            _db,
            _inventory,
            new FakeProjectBudgetService(),
            freeze,
            _user,
            poReceipt,
            new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(),
            storage,
            _activity);

        _exports = new ExportApplicationService(
            _db,
            _inventory,
            freeze,
            _user,
            new FakeWmsCatalogQueryService(),
            _imports,
            _activity);

        _reports = new WmsReportService(_db);
        _notifications = new WmsNotificationService(_db, _user);

        SeedBaseline();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Dispose();
    }

    private void SeedBaseline()
    {
        _db.WmsSettings.AddRange(
            new WmsSetting { Key = WmsSettingsKeys.GeneralWarehouseId, Value = WmsWarehouseIds.General },
            new WmsSetting { Key = WmsSettingsKeys.FactoryWarehouseId, Value = WmsWarehouseIds.Factory });
        _db.WmsWarehouses.AddRange(
            new WmsWarehouse { Id = WmsWarehouseIds.General, Code = "KHO-TONG", Name = "Kho tồn", Group = "Kho tồn", Status = "active" },
            new WmsWarehouse { Id = WmsWarehouseIds.Factory, Code = "KHO-NHA-MAY", Name = "Kho vật tư phụ", Group = "Kho vật tư phụ", Status = "active" });
        _db.Projects.Add(new Project
        {
            ProjectCode = "48.WOOFUNG",
            ProjectName = "Dự án Woofung 48",
            PmName = "PM Test",
            StartDate = new DateOnly(2026, 1, 1),
            Status = ProjectStatus.Active,
        });
        _db.Materials.AddRange(
            new Material { MaterialCode = "BACDANVITTAI", MaterialName = "Bạc đạn UCF212", CategoryId = 1, Unit = "Cái", IsActive = true },
            new Material { MaterialCode = "THEPTAM10", MaterialName = "Thép tấm 10mm", CategoryId = 1, Unit = "Tấm", IsActive = true });
        _db.SaveChanges();
    }

    private ImportsController BuildImportsController(bool canViewPrices, params string[] permissions)
    {
        var actor = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AccountantRole],
            Permissions = [.. permissions, ProjectWarehouseAccessService.OperateAllProjectsPermission],
        };
        var claims = permissions.Select(p => new Claim(PermissionCatalog.ClaimType, p)).ToList();
        if (canViewPrices && !permissions.Contains(PriceVisibility.Permission, StringComparer.Ordinal))
            claims.Add(new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission));

        return new ImportsController(
            _imports,
            new ImportExcelService(_db),
            _excel,
            new CreateImportValidator(),
            new FakeFileStorage(),
            new ProjectWarehouseAccessService(_db, actor),
            _db,
            actor)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
                },
            },
        };
    }

    // ---------- A.1: MISA Excel Import Export ----------

    [Fact]
    public async Task A1_MisaImportWorkbook_SingleSheet_Exact11And9Cols_VnApprovedDate_KgPrice_AndFormula()
    {
        // UTC 2026-12-15T18:00:00Z == VN 2026-12-16 01:00 (+07:00)
        var approvedLateUtc = new DateTime(2026, 12, 15, 18, 0, 0, DateTimeKind.Utc);
        var approvedEarlierUtc = new DateTime(2026, 12, 15, 2, 0, 0, DateTimeKind.Utc);

        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "PN-APP-1",
                TransactionType = TransactionType.Import,
                ProjectCode = "48.WOOFUNG",
                BeneficiaryProjectCode = "48.WOOFUNG",
                SupplierName = "NCC Header",
                InvoiceNumber = "HD-100",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = approvedEarlierUtc,
                CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "PN-APP-1",
                        MaterialCode = "THEPTAM10",
                        MaterialNameSnapshot = "Thép tấm 10mm",
                        UnitSnapshot = "Tấm",
                        Quantity = 3m,
                        UnitPrice = 20_000m,
                        KgPerUnit = 50m,
                        VatPercent = 10m,
                        SupplierName = "NCC Dòng Riêng",
                    },
                ],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "PN-FAC-2",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                SupplierName = "THANHPHATACHAU",
                InvoiceNumber = "HD-101",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = approvedLateUtc,
                CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new WarehouseTransactionItem
                    {
                        TicketCode = "PN-FAC-2",
                        MaterialCode = "BACDANVITTAI",
                        MaterialNameSnapshot = "Bạc đạn UCF212",
                        UnitSnapshot = "Cái",
                        Quantity = 2m,
                        UnitPrice = 1000m,
                    },
                ],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "PN-PEND-EXCLUDE",
                TransactionType = TransactionType.Import,
                ProjectCode = "48.WOOFUNG",
                BeneficiaryProjectCode = "48.WOOFUNG",
                ApprovalStatus = ApprovalStatus.Pending,
                CreatedAt = approvedEarlierUtc,
                Items = [new WarehouseTransactionItem { TicketCode = "PN-PEND-EXCLUDE", MaterialCode = "BACDANVITTAI", Quantity = 5m, UnitPrice = 999m }],
            },
            new WarehouseTransaction
            {
                Id = Guid.NewGuid(),
                TicketCode = "PN-DRAFT-EXCLUDE",
                TransactionType = TransactionType.Import,
                ProjectCode = "48.WOOFUNG",
                BeneficiaryProjectCode = "48.WOOFUNG",
                ApprovalStatus = ApprovalStatus.Draft,
                CreatedAt = approvedEarlierUtc,
                Items = [new WarehouseTransactionItem { TicketCode = "PN-DRAFT-EXCLUDE", MaterialCode = "BACDANVITTAI", Quantity = 5m, UnitPrice = 999m }],
            });
        await _db.SaveChangesAsync();

        // ListApprovedForExportAsync filters by VN ApprovedAt (not CreatedAt) and Approved only
        var dec15Only = await _imports.ListApprovedForExportAsync(
            new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 15), CancellationToken.None);
        Assert.Single(dec15Only);
        Assert.Equal("PN-APP-1", dec15Only[0].VoucherCode);

        var dec16Only = await _imports.ListApprovedForExportAsync(
            new DateOnly(2026, 12, 16), new DateOnly(2026, 12, 16), CancellationToken.None);
        Assert.Single(dec16Only);
        Assert.Equal("PN-FAC-2", dec16Only[0].VoucherCode);

        // Controller ExportExcel: status="" or "all" STILL excludes Draft/Pending
        var accCtrl = BuildImportsController(canViewPrices: true, "wms.imports.view:all", PriceVisibility.Permission);
        var fileAll = Assert.IsType<FileContentResult>(
            await accCtrl.ExportExcel(null, null, status: "all", search: null, isInvoiced: null, ct: CancellationToken.None));

        using (var ms = new MemoryStream(fileAll.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            Assert.Equal(1, wb.Worksheets.Count);
            var ws = wb.Worksheet(1);
            Assert.Equal("File nhập kho misa", ws.Name);

            var headers = Enumerable.Range(1, 11).Select(c => ws.Cell(1, c).GetString()).ToList();
            Assert.Equal(
                ["Ngày", "Phiếu NK", "Nhà cung cấp", "Số hóa đơn", "Tên hàng hóa", "Mã hàng hóa", "ĐVT", "S.LG", "Đơn giá", "Thành tiền", "Công trình"],
                headers);
            Assert.DoesNotContain(headers, h => h.Contains("VAT", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(XLColor.FromHtml("#CCCCFF"), ws.Cell(1, 1).Style.Fill.BackgroundColor);
            Assert.True(ws.AutoFilter.IsEnabled);

            // Row 2: PN-APP-1 (approvedEarlierUtc -> 2026-12-15 VN date)
            Assert.Equal(new DateTime(2026, 12, 15), ws.Cell(2, 1).GetDateTime());
            Assert.Equal("dd/MM/yyyy", ws.Cell(2, 1).Style.NumberFormat.Format);
            Assert.Equal("PN-APP-1", ws.Cell(2, 2).GetString());
            Assert.Equal("NCC Dòng Riêng", ws.Cell(2, 3).GetString());
            Assert.Equal("HD-100", ws.Cell(2, 4).GetString());
            Assert.Equal("Thép tấm 10mm", ws.Cell(2, 5).GetString());
            Assert.Equal("THEPTAM10", ws.Cell(2, 6).GetString());
            Assert.Equal("Tấm", ws.Cell(2, 7).GetString());
            Assert.Equal(3m, ws.Cell(2, 8).GetValue<decimal>());
            Assert.Equal(1_000_000m, ws.Cell(2, 9).GetValue<decimal>()); // 20_000 * 50 kg/đvt
            Assert.Equal("I2*H2", ws.Cell(2, 10).FormulaA1.TrimStart('='));
            Assert.Equal("48.WOOFUNG", ws.Cell(2, 11).GetString());

            // Row 3: PN-FAC-2 (approvedLateUtc -> 2026-12-16 VN date)
            Assert.Equal(new DateTime(2026, 12, 16), ws.Cell(3, 1).GetDateTime());
            Assert.Equal("PN-FAC-2", ws.Cell(3, 2).GetString());
            Assert.Equal("Kho vật tư phụ", ws.Cell(3, 11).GetString());
            Assert.True(ws.Cell(4, 1).IsEmpty());
        }

        // Controller ExportExcel: status="pending" returns empty MISA workbook (headers only)
        var filePending = Assert.IsType<FileContentResult>(
            await accCtrl.ExportExcel(null, null, status: "pending", search: null, isInvoiced: null, ct: CancellationToken.None));
        using (var ms = new MemoryStream(filePending.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            Assert.Single(wb.Worksheet(1).RowsUsed());
        }

        // Controller ExportExcel: CanViewPrices == false omits Đơn giá & Thành tiền (9 cols)
        var keeperCtrl = BuildImportsController(canViewPrices: false, "wms.imports.view:all");
        var fileMasked = Assert.IsType<FileContentResult>(
            await keeperCtrl.ExportExcel(null, null, status: null, search: null, isInvoiced: null, ct: CancellationToken.None));
        using (var ms = new MemoryStream(fileMasked.FileContents))
        using (var wb = new XLWorkbook(ms))
        {
            var ws = wb.Worksheet(1);
            var headers = Enumerable.Range(1, 11).Select(c => ws.Cell(1, c).GetString()).Where(s => !string.IsNullOrEmpty(s)).ToList();
            Assert.Equal(
                ["Ngày", "Phiếu NK", "Nhà cung cấp", "Số hóa đơn", "Tên hàng hóa", "Mã hàng hóa", "ĐVT", "S.LG", "Công trình"],
                headers);
            Assert.Equal("48.WOOFUNG", ws.Cell(2, 9).GetString());
        }
    }

    // ---------- A.2: Export Item Notes & 3-Signature Layout ----------

    [Fact]
    public async Task A2_SingleExport_PersistsLineNotes_AndBuilds6ColExcelWith3CenteredSignatures()
    {
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "48.WOOFUNG",
            MaterialCode = "BACDANVITTAI",
            ActualImportQty = 20m,
        });
        await _db.SaveChangesAsync();

        var created = await _exports.CreateAsync(new CreateExportDto(
            VoucherCode: "",
            Date: "15/12/2026",
            SoCode: "SO-001",
            Customer: "Công ty A",
            WarehouseId: "",
            Items: [new ExportItemDto("BACDANVITTAI", "BACDANVITTAI", "Bạc đạn UCF212", 5m, "Cái", "  Giao gấp khu A  ")],
            Status: "draft",
            CreatedBy: "Thủ kho",
            Note: "Xuất thi công",
            Project: "48.WOOFUNG"));

        Assert.Equal("Giao gấp khu A", Assert.Single(created.Items).Notes);

        var updated = await _exports.UpdateAsync(created.Id, new CreateExportDto(
            VoucherCode: created.VoucherCode,
            Date: "15/12/2026",
            SoCode: "SO-001",
            Customer: "Công ty A",
            WarehouseId: "",
            Items: [new ExportItemDto("BACDANVITTAI", "BACDANVITTAI", "Bạc đạn UCF212", 6m, "Cái", "  Ghi chú mới  ")],
            Status: "pending",
            CreatedBy: "Thủ kho",
            Note: "Xuất thi công",
            Project: "48.WOOFUNG"));

        Assert.NotNull(updated);
        Assert.Equal("Ghi chú mới", Assert.Single(updated!.Items).Notes);

        var bytes = _excel.BuildSingleExportWorkbook(updated);
        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheet(1);

        var headerRow = ws.RowsUsed().First(r => r.Cell(1).GetString() == "STT").RowNumber();
        var tableHeaders = Enumerable.Range(1, 6).Select(c => ws.Cell(headerRow, c).GetString()).ToList();
        Assert.Equal(["STT", "Mã VT", "Tên vật tư", "ĐVT", "SL", "Ghi chú"], tableHeaders);

        var dataRow = headerRow + 1;
        Assert.Equal("Ghi chú mới", ws.Cell(dataRow, 6).GetString());
        Assert.True(ws.Cell(dataRow, 6).Style.Alignment.WrapText);

        var sigRow = ws.RowsUsed().First(r => r.Cell(1).GetString() == "Người lập phiếu").RowNumber();
        Assert.Equal("Người lập phiếu", ws.Cell(sigRow, 1).GetString());
        Assert.Equal("Thủ kho (xuất/nhận) / Chỉ huy công trình", ws.Cell(sigRow, 3).GetString());
        Assert.Equal("Trưởng bộ phận", ws.Cell(sigRow, 5).GetString());

        Assert.Contains(ws.MergedRanges, r => r.RangeAddress.FirstAddress.RowNumber == sigRow && r.RangeAddress.FirstAddress.ColumnNumber == 1 && r.RangeAddress.LastAddress.ColumnNumber == 2);
        Assert.Contains(ws.MergedRanges, r => r.RangeAddress.FirstAddress.RowNumber == sigRow && r.RangeAddress.FirstAddress.ColumnNumber == 3 && r.RangeAddress.LastAddress.ColumnNumber == 4);
        Assert.Contains(ws.MergedRanges, r => r.RangeAddress.FirstAddress.RowNumber == sigRow && r.RangeAddress.FirstAddress.ColumnNumber == 5 && r.RangeAddress.LastAddress.ColumnNumber == 6);
        Assert.Equal(XLAlignmentHorizontalValues.Center, ws.Cell(sigRow, 1).Style.Alignment.Horizontal);
        Assert.Equal(XLAlignmentHorizontalValues.Center, ws.Cell(sigRow, 3).Style.Alignment.Horizontal);
        Assert.Equal(XLAlignmentHorizontalValues.Center, ws.Cell(sigRow, 5).Style.Alignment.Horizontal);
    }

    // ---------- A.3: Accounting XNT Direct Source Label ----------

    [Fact]
    public async Task A3_AccountingReport_UsesXuatThangCongTrinhLabel_NeverDuaThang()
    {
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-DIRECT-XNT",
            TransactionType = TransactionType.Import,
            ProjectCode = "48.WOOFUNG",
            BeneficiaryProjectCode = "48.WOOFUNG",
            IsDirectProcurement = true,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-DIRECT-XNT",
                    MaterialCode = "BACDANVITTAI",
                    Quantity = 4m,
                    UnitPrice = 5000m,
                },
            ],
        });
        await _db.SaveChangesAsync();

        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 31);
        var s1 = await _reports.GetAccountingSummaryAsync(from, to);
        var s2 = await _reports.GetProjectXntSummaryAsync(from, to, "48.WOOFUNG", null);
        var s3 = await _reports.GetProjectXntDetailAsync(from, to, "48.WOOFUNG", null);

        var detailRow = Assert.Single(s3);
        Assert.Equal("Xuất thẳng công trình", detailRow.WarehouseName);

        var bytes = _reports.BuildAccountingWorkbook(s1, s2, s3, includeValues: true);
        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);

        var allTexts = wb.Worksheets.SelectMany(ws => ws.CellsUsed().Select(c => c.GetString())).ToList();
        Assert.Contains("Xuất thẳng công trình", allTexts);
        Assert.DoesNotContain(allTexts, t => t.Contains("Đưa thẳng công trình", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- A.4: InvoiceDate, DnttNumber, Suggested DNTTs, Safe Unapprove Reset & Alert ----------

    [Fact]
    public async Task A4_InvoiceMetadata_SuggestedDntts_SplitPerms_AndAdminUnapproveSafeResetWithNotification()
    {
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-2026-077",
            PlanCode = "KHMH-2026-077",
            ProjectCode = "48.WOOFUNG",
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
        });
        _db.PurchasePayments.AddRange(
            new PurchasePayment { Code = "DNTT-077-1", PoCode = "PO-2026-077", StageNumber = 1, Status = PurchasePaymentStatuses.Paid },
            new PurchasePayment { Code = "DNTT-077-2", PoCode = "PO-2026-077", StageNumber = 2, Status = PurchasePaymentStatuses.Submitted },
            new PurchasePayment { Code = "DNTT-077-CANC", PoCode = "PO-2026-077", StageNumber = 3, Status = PurchasePaymentStatuses.Cancelled });
        await _db.SaveChangesAsync();

        var imp = await _imports.CreateAsync(new CreateImportDto(
            "", "15/12/2026", "NCC A", "PO-2026-077", 5000m, "pending", "pending", "", "",
            [new ImportItemDto("BACDANVITTAI", "BACDANVITTAI", "Bạc đạn UCF212", 5m, "Cái", 1000m)],
            "Admin", "", "", false, "48.WOOFUNG"));

        var loadedBefore = await _imports.GetByIdAsync(imp.Id);
        Assert.NotNull(loadedBefore);
        Assert.Equal(["DNTT-077-1", "DNTT-077-2"], loadedBefore!.SuggestedDnttNumbers);

        await _imports.ApproveAsync(imp.Id);

        var invoiceOnlyCtrl = BuildImportsController(canViewPrices: true, "wms.imports.invoice", PriceVisibility.Permission);
        var confirmOnlyCtrl = BuildImportsController(canViewPrices: true, "wms.imports.invoice_confirm", PriceVisibility.Permission);

        var invoiceDate = new DateOnly(2026, 12, 18);
        var draftSave = Assert.IsType<OkObjectResult>((await invoiceOnlyCtrl.UpdateInvoice(
            imp.Id,
            new UpdateImportInvoiceRequest("HD-A4-01", false, invoiceDate, "DNTT-077-1, DNTT-077-2"),
            CancellationToken.None)).Result);
        var draftDto = Assert.IsType<ImportDto>(draftSave.Value);
        Assert.Equal("HD-A4-01", draftDto.InvoiceNumber);
        Assert.Equal(invoiceDate, draftDto.InvoiceDate);
        Assert.Equal("DNTT-077-1, DNTT-077-2", draftDto.DnttNumber);
        Assert.False(draftDto.IsInvoiced);

        // Confirm-only user toggling IsInvoiced = true without passing date/DNTT preserves InvoiceDate & DnttNumber
        var confirmedRes = Assert.IsType<OkObjectResult>((await confirmOnlyCtrl.UpdateInvoice(
            imp.Id,
            new UpdateImportInvoiceRequest(null, true, null, null),
            CancellationToken.None)).Result);
        var confirmedDto = Assert.IsType<ImportDto>(confirmedRes.Value);
        Assert.True(confirmedDto.IsInvoiced);
        Assert.Equal(invoiceDate, confirmedDto.InvoiceDate);
        Assert.Equal("DNTT-077-1, DNTT-077-2", confirmedDto.DnttNumber);

        // Confirm-only user cannot alter InvoiceDate or DnttNumber
        Assert.IsType<ForbidResult>((await confirmOnlyCtrl.UpdateInvoice(
            imp.Id,
            new UpdateImportInvoiceRequest(null, true, new DateOnly(2026, 12, 19), null),
            CancellationToken.None)).Result);
        Assert.IsType<ForbidResult>((await confirmOnlyCtrl.UpdateInvoice(
            imp.Id,
            new UpdateImportInvoiceRequest(null, true, null, "DNTT-OTHER"),
            CancellationToken.None)).Result);

        // DnttNumber > 200 chars rejected cleanly
        await Assert.ThrowsAsync<DomainRuleException>(() => _imports.UpdateInvoiceAsync(
            imp.Id,
            new UpdateImportInvoiceRequest("HD-A4-01", true, invoiceDate, new string('X', 201))));

        // Admin Unapprove MUST NOT block when IsInvoiced == true; resets IsInvoiced but preserves draft text
        var unapproved = await _imports.UnapproveAsync(imp.Id);
        Assert.NotNull(unapproved);
        Assert.Equal("pending", unapproved!.Status);
        Assert.False(unapproved.IsInvoiced);
        Assert.Null(unapproved.InvoicedBy);
        Assert.Null(unapproved.InvoicedAt);
        Assert.Equal("HD-A4-01", unapproved.InvoiceNumber);
        Assert.Equal(invoiceDate, unapproved.InvoiceDate);
        Assert.Equal("DNTT-077-1, DNTT-077-2", unapproved.DnttNumber);

        // Detailed audit log written
        var audit = Assert.Single(_activity.Events, e => e.Action == ActivityActions.ImportUnapproved && e.EntityCode == unapproved.VoucherCode);
        Assert.Contains("HD-A4-01", audit.Message);
        Assert.Contains("DNTT-077-1, DNTT-077-2", audit.Message);

        // Accountant receives pending reconciliation alert; warehouse keeper does not
        var accNotifs = await _notifications.GetPendingAsync(["wms.imports.view:all", "wms.imports.invoice"]);
        Assert.Contains(accNotifs.Items, n =>
            n.Kind == "import"
            && n.VoucherCode == unapproved.VoucherCode
            && n.Title == "Phiếu nhập có hóa đơn vừa bị hủy duyệt"
            && n.Route == "/warehouse/import");

        var keeperNotifs = await _notifications.GetPendingAsync(["wms.imports.view:all"]);
        Assert.DoesNotContain(keeperNotifs.Items, n => n.Title == "Phiếu nhập có hóa đơn vừa bị hủy duyệt");
    }

    private sealed class CapturingActivityEventWriter : IActivityEventWriter
    {
        public List<ActivityEventWriteRequest> Events { get; } = [];

        public Task WriteAsync(ActivityEventWriteRequest request, CancellationToken ct = default)
        {
            Events.Add(request);
            return Task.CompletedTask;
        }
    }
}
