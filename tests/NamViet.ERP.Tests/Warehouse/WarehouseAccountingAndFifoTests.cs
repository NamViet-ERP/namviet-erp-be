using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Warehouse;

public class WarehouseAccountingAndFifoTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly InventoryDomainService _inventory;

    public WarehouseAccountingAndFifoTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _inventory = new InventoryDomainService(_db);
        SeedBaseline();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private void SeedBaseline()
    {
        _db.Projects.AddRange(
            new Project
            {
                ProjectCode = "DA-2026-001",
                ProjectName = "Nhà máy A",
                ProjectType = ProjectType.Project,
                PmName = "Nguyễn Văn A",
                StartDate = new DateOnly(2026, 1, 1),
                Status = ProjectStatus.Active,
            },
            new Project
            {
                ProjectCode = "DA-2026-002",
                ProjectName = "Nhà máy B",
                ProjectType = ProjectType.Project,
                PmName = "Trần Thị B",
                StartDate = new DateOnly(2026, 1, 1),
                Status = ProjectStatus.Active,
            });

        _db.Materials.AddRange(
            new Material { MaterialCode = "VT-001", MaterialName = "Ống thép D50", Unit = "cây", IsActive = true },
            new Material { MaterialCode = "VT-002", MaterialName = "Van bi DN50", Unit = "cái", IsActive = true });

        _db.WmsWarehouses.AddRange(
            new WmsWarehouse { Id = WmsWarehouseIds.General, Code = WmsWarehouseIds.General, Name = "Vật tư chính", Group = "Kho công ty", Status = "active" },
            new WmsWarehouse { Id = WmsWarehouseIds.Factory, Code = WmsWarehouseIds.Factory, Name = "Kho vật tư phụ", Group = "Kho công ty", Status = "active" });

        _db.SaveChanges();
    }

    private static ClaimsPrincipal BuildPrincipal(bool canViewPrices)
    {
        var claims = canViewPrices
            ? new[] { new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission) }
            : Array.Empty<Claim>();
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public string Name { get; init; } = "Kế toán Test";
        public string Email { get; init; } = "kt@namviet.vn";
        public string EmployeeCode => "NV-001";
        public int? EmployeeId => 1;
        public IReadOnlyList<string> Roles { get; init; } = [RolePermissionTemplates.AdminRole];
        public IReadOnlyList<string> Permissions { get; init; } = [];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) => true;
    }

    [Fact]
    public async Task Project_fifo_unit_price_consumes_lots_in_chronological_order()
    {
        var t1 = new WarehouseTransaction
        {
            TicketCode = "NK-0001",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem { TicketCode = "NK-0001", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }
            ]
        };
        var t2 = new WarehouseTransaction
        {
            TicketCode = "KC-0001",
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.General,
            ToWarehouseId = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem { TicketCode = "KC-0001", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 150_000m }
            ]
        };
        var xk1 = new WarehouseTransaction
        {
            TicketCode = "XK-0001",
            TransactionType = TransactionType.Export,
            ProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 6, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 6, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem { TicketCode = "XK-0001", MaterialCode = "VT-001", Quantity = 6m, UnitPrice = 100_000m }
            ]
        };
        _db.WarehouseTransactions.AddRange(t1, t2, xk1);
        await _db.SaveChangesAsync();

        // Remaining: 4 @ 100,000 + 10 @ 150,000. Exporting 8 consumes 4*100k + 4*150k = 1,000,000 / 8 = 125,000.
        var fifoPrice = await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-001", 8m);
        Assert.Equal(125_000m, fifoPrice);

        // No incoming lots for VT-002 -> returns 0 so caller falls back to catalog WAC.
        var emptyFifo = await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-002", 5m);
        Assert.Equal(0m, emptyFifo);
    }

    [Fact]
    public async Task Sheet1_accounting_summary_separates_company_warehouses_excludes_direct_and_uses_opening_in_wac()
    {
        // Opening (2026-02-15): wh-general imports 10 @ 100,000 = 1,000,000
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-0010",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 2, 15, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 2, 15, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-0010", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
        });

        // Period (2026-03-10): wh-general imports 10 @ 200,000 = 2,000,000
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-0011",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-0011", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 200_000m }]
        });

        // Period (2026-03-12): wh-general transfers 5 to DA-2026-001 -> WAC = (1M + 2M) / (10 + 10) = 150,000 -> ExportVal = 750,000
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "KC-0011",
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.General,
            ToWarehouseId = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 12, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 12, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "KC-0011", MaterialCode = "VT-001", Quantity = 5m, UnitPrice = 999_999m }]
        });

        // Period (2026-03-14): wh-factory imports 4 @ 50,000 = 200,000
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-0012",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.Factory,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 14, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 14, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-0012", MaterialCode = "VT-002", Quantity = 4m, UnitPrice = 50_000m }]
        });

        // Direct procurement (must be excluded from Sheet 1)
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-0013",
            TransactionType = TransactionType.Import,
            WarehouseId = null,
            ProjectCode = "DA-2026-001",
            IsDirectProcurement = true,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 15, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 15, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-0013", MaterialCode = "VT-001", Quantity = 100m, UnitPrice = 300_000m }]
        });

        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var result = await reportService.GetAccountingSummaryAsync(
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));

        Assert.Equal(2, result.Rows.Count);

        var generalRow = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.General);
        Assert.Equal("Vật tư chính", generalRow.WarehouseName);
        Assert.Equal(10m, generalRow.OpeningQty);
        Assert.Equal(1_000_000m, generalRow.OpeningValue);
        Assert.Equal(10m, generalRow.ImportQty);
        Assert.Equal(2_000_000m, generalRow.ImportValue);
        Assert.Equal(5m, generalRow.ExportQty);
        Assert.Equal(750_000m, generalRow.ExportValue);
        Assert.Equal(15m, generalRow.ClosingQty);
        Assert.Equal(2_250_000m, generalRow.ClosingValue);

        var factoryRow = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.Factory);
        Assert.Equal("Kho vật tư phụ", factoryRow.WarehouseName);
        Assert.Equal(4m, factoryRow.ImportQty);
        Assert.Equal(200_000m, factoryRow.ImportValue);
        Assert.Equal(4m, factoryRow.ClosingQty);
    }

    [Fact]
    public async Task Sheet2_and_Sheet3_project_xnt_separates_direct_vs_warehouse_includes_KC_HT_and_masks_prices()
    {
        // Opening warehouse import for DA-2026-001 (Feb 2026)
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-0020",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 2, 20, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 2, 20, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-0020", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
        });

        // Period Transfer KC from wh-factory to DA-2026-001
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "KC-0020",
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.Factory,
            ToWarehouseId = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "KC-0020", MaterialCode = "VT-001", Quantity = 5m, UnitPrice = 120_000m }]
        });

        // Period ExportReturn HT to DA-2026-001
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "HT-0020",
            TransactionType = TransactionType.ExportReturn,
            ProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 8, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 8, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "HT-0020", MaterialCode = "VT-001", Quantity = 2m, UnitPrice = 100_000m }]
        });

        // Period Direct Procurement NK (without linked XK -> records both Import & Export in Sheet 2)
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-0021",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            IsDirectProcurement = true,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-0021", MaterialCode = "VT-002", Quantity = 8m, UnitPrice = 50_000m }]
        });

        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var from = new DateOnly(2026, 3, 1);
        var to = new DateOnly(2026, 3, 31);

        var summary = await reportService.GetProjectXntSummaryAsync(from, to, "DA-2026-001", null);
        Assert.Equal(2, summary.Count);

        var whRow = Assert.Single(summary, r => r.SourceType == "warehouse");
        Assert.Equal(10m, whRow.OpeningQty);
        Assert.Equal(1_000_000m, whRow.OpeningValue);
        Assert.Equal(7m, whRow.ImportQty); // 5 (KC) + 2 (HT)
        Assert.Equal(800_000m, whRow.ImportValue);
        Assert.Equal(17m, whRow.ClosingQty);

        var directRow = Assert.Single(summary, r => r.SourceType == "direct");
        Assert.Equal(8m, directRow.ImportQty);
        Assert.Equal(8m, directRow.ExportQty);
        Assert.Equal(0m, directRow.ClosingQty);

        var detail = await reportService.GetProjectXntDetailAsync(from, to, "DA-2026-001", null);
        Assert.Contains(detail, d => d.TicketCode == "KC-0020" && d.ImportQty == 5m);
        Assert.Contains(detail, d => d.TicketCode == "HT-0020" && d.ImportQty == 2m);
        Assert.Contains(detail, d => d.TicketCode == "NK-0021" && d.SourceType == "direct");

        // Controller masks prices when user cannot view prices
        var controller = new WmsReportsController(reportService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: false) }
            }
        };
        var maskedDetailResult = Assert.IsType<OkObjectResult>((await controller.ProjectDetail(from, to, "DA-2026-001", null, CancellationToken.None)).Result);
        var maskedRows = Assert.IsAssignableFrom<IReadOnlyList<WmsProjectXntDetailRowDto>>(maskedDetailResult.Value);
        Assert.All(maskedRows, r =>
        {
            Assert.Equal(0m, r.ImportUnitPrice);
            Assert.Equal(0m, r.ImportAmount);
            Assert.Equal(0m, r.ExportUnitPrice);
            Assert.Equal(0m, r.ExportAmount);
        });

        // Workbook has 3 sheets and omits price columns when includeValues=false
        var hiddenBytes = reportService.BuildAccountingWorkbook(
            await reportService.GetAccountingSummaryAsync(from, to),
            summary,
            detail,
            includeValues: false);
        using var wb = new XLWorkbook(new MemoryStream(hiddenBytes));
        Assert.True(wb.Worksheets.Contains("TỔNG HỢP TỒN KHO"));
        Assert.True(wb.Worksheets.Contains("TỔNG XUẤT NHẬP TỒN DỰ ÁN"));
        Assert.True(wb.Worksheets.Contains("CHI TIẾT XUẤT NHẬP TỒN DỰ ÁN"));
        var s1Headers = wb.Worksheet("TỔNG HỢP TỒN KHO").Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        Assert.DoesNotContain("Giá trị nhập", s1Headers);
    }

    [Fact]
    public async Task Company_warehouse_stocktake_create_approve_adjusts_and_unapprove_reverses_warehouse_inventory()
    {
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.General,
            MaterialCode = "VT-001",
            Qty = 50m,
        });
        await _db.SaveChangesAsync();

        var currentUser = new TestCurrentUser();
        var projectAccess = new ProjectWarehouseAccessService(_db, currentUser);
        var stocktakeService = new StocktakeApplicationService(_db, _inventory);
        var stocktakeController = new StocktakesController(_db, currentUser, projectAccess, stocktakeService, _inventory)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: true) }
            }
        };
        var stockController = new StockController(_db, _inventory, currentUser);

        // Verify GET /api/stock/warehouse/wh-general
        var stockResult = Assert.IsType<OkObjectResult>((await stockController.GetWarehouseStock(WmsWarehouseIds.General, CancellationToken.None)).Result);
        var stockItems = Assert.IsAssignableFrom<List<WarehouseStockItemDto>>(stockResult.Value);
        var vt001Stock = Assert.Single(stockItems);
        Assert.Equal("VT-001", vt001Stock.MaterialCode);
        Assert.Equal(50m, vt001Stock.Qty);

        // Create stocktake for wh-general (actual 47 -> diff -3)
        var createResult = Assert.IsType<OkObjectResult>((await stocktakeController.Create(new CreateStocktakeDto(
            VoucherCode: null,
            Date: "2026-03-15",
            CreatedBy: "Kế toán Test",
            Status: "pending",
            WarehouseId: WmsWarehouseIds.General,
            WarehouseName: "Vật tư chính",
            Condition: "counting",
            IsFrozen: false,
            Note: "Kiểm kê định kỳ kho chính",
            Items: [new StocktakeItemDto("VT-001", "VT-001", "Ống thép D50", 0m, 47m, 0m, null)]
        ), CancellationToken.None)).Result);
        var created = Assert.IsType<StocktakeDto>(createResult.Value);
        Assert.Equal(WmsWarehouseIds.General, created.WarehouseId);
        Assert.Equal(50m, created.Items[0].SystemQty);
        Assert.Equal(-3m, created.Items[0].Diff);

        // Approve -> WarehouseInventories.Qty becomes 47
        var approveResult = Assert.IsType<OkObjectResult>((await stocktakeController.Approve(created.Id, CancellationToken.None)).Result);
        var approved = Assert.IsType<StocktakeDto>(approveResult.Value);
        Assert.Equal("approved", approved.Status);
        var invAfterApprove = await _db.WarehouseInventories.FirstAsync(i => i.WarehouseId == WmsWarehouseIds.General && i.MaterialCode == "VT-001");
        Assert.Equal(47m, invAfterApprove.Qty);

        // Unapprove -> WarehouseInventories.Qty reverses back to 50
        var unapproveResult = Assert.IsType<OkObjectResult>((await stocktakeController.Unapprove(created.Id, CancellationToken.None)).Result);
        var unapproved = Assert.IsType<StocktakeDto>(unapproveResult.Value);
        Assert.Equal("pending", unapproved.Status);
        var invAfterUnapprove = await _db.WarehouseInventories.FirstAsync(i => i.WarehouseId == WmsWarehouseIds.General && i.MaterialCode == "VT-001");
        Assert.Equal(50m, invAfterUnapprove.Qty);
    }

    [Fact]
    public async Task Sequential_export_approvals_recompute_fifo_price_for_pending_exports()
    {
        // Two incoming lots at different prices (Lot #1: 10 @ 100,000, Lot #2: 10 @ 200,000)
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                TicketCode = "NK-FIFO-01",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-FIFO-01", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-FIFO-02",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-FIFO-02", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 200_000m }]
            });
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-2026-001",
            MaterialCode = "VT-001",
            ActualImportQty = 20m,
        });
        await _db.SaveChangesAsync();

        var exports = CreateExportService();

        CreateExportDto BuildPendingExport(string code) => new(
            VoucherCode: code,
            Date: "10/03/2026",
            SoCode: "SO-FIFO",
            Customer: "Công trình A",
            WarehouseId: WmsWarehouseIds.General,
            Items: [new ExportItemDto("VT-001", "VT-001", "Ống thép D50", 10m, "cây")],
            Status: "pending",
            CreatedBy: "Kế toán Test",
            Note: "",
            Project: "DA-2026-001");

        // Both exports created as pending before either is approved
        var pending1 = await exports.CreateAsync(BuildPendingExport("XK-FIFO-01"));
        var pending2 = await exports.CreateAsync(BuildPendingExport("XK-FIFO-02"));

        // Approve sequentially: Export 1 consumes Lot #1 (100,000), Export 2 recomputes FIFO -> Lot #2 (200,000)
        var approved1 = await exports.ApproveAsync(pending1.Id);
        var approved2 = await exports.ApproveAsync(pending2.Id);
        Assert.NotNull(approved1);
        Assert.NotNull(approved2);
        Assert.Equal("approved", approved1.Status);
        Assert.Equal("approved", approved2.Status);

        var tx1 = await _db.WarehouseTransactions.Include(t => t.Items).SingleAsync(t => t.TicketCode == "XK-FIFO-01");
        var tx2 = await _db.WarehouseTransactions.Include(t => t.Items).SingleAsync(t => t.TicketCode == "XK-FIFO-02");
        Assert.Equal(100_000m, Assert.Single(tx1.Items).UnitPrice);
        Assert.Equal(200_000m, Assert.Single(tx2.Items).UnitPrice);
    }

    [Fact]
    public async Task Sheet1_accounting_summary_includes_approved_company_stocktake_surplus_and_shortage()
    {
        var importAt = DateTime.UtcNow.AddDays(-2);
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-STK-01",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = importAt,
            CreatedAt = importAt,
            Items =
            [
                new WarehouseTransactionItem { TicketCode = "NK-STK-01", MaterialCode = "VT-001", Quantity = 50m, UnitPrice = 100_000m },
                new WarehouseTransactionItem { TicketCode = "NK-STK-01", MaterialCode = "VT-002", Quantity = 30m, UnitPrice = 200_000m }
            ]
        });
        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-001", Qty = 50m },
            new WarehouseInventory { WarehouseId = WmsWarehouseIds.General, MaterialCode = "VT-002", Qty = 30m });

        var stocktakeId = "kk-gen-01";
        _db.Stocktakes.Add(new Stocktake
        {
            Id = stocktakeId,
            VoucherCode = "KK-GEN-01",
            VoucherDate = DateOnly.FromDateTime(DateTime.UtcNow),
            CreatedById = Guid.NewGuid(),
            CreatedByName = "Kế toán Test",
            Status = "pending",
            WarehouseId = WmsWarehouseIds.General,
            WarehouseName = "Vật tư chính",
            Condition = "counting",
            IsFrozen = false,
            Note = "Kiểm kê kho chính",
            Items =
            [
                new StocktakeItem { StocktakeId = stocktakeId, MaterialCode = "VT-001", Sku = "VT-001", Name = "Ống thép D50", SystemQty = 50m, ActualQty = 55m, Diff = 5m },
                new StocktakeItem { StocktakeId = stocktakeId, MaterialCode = "VT-002", Sku = "VT-002", Name = "Van bi DN50", SystemQty = 30m, ActualQty = 27m, Diff = -3m }
            ]
        });
        await _db.SaveChangesAsync();

        var stocktakeService = new StocktakeApplicationService(_db, _inventory);
        var approved = await stocktakeService.ApproveAsync(stocktakeId);
        Assert.NotNull(approved);
        Assert.Equal("approved", approved.Status);

        var reportService = new WmsReportService(_db);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var result = await reportService.GetAccountingSummaryAsync(today.AddDays(-5), today.AddDays(1));

        var invVt001 = await _db.WarehouseInventories.AsNoTracking()
            .SingleAsync(i => i.WarehouseId == WmsWarehouseIds.General && i.MaterialCode == "VT-001");
        var invVt002 = await _db.WarehouseInventories.AsNoTracking()
            .SingleAsync(i => i.WarehouseId == WmsWarehouseIds.General && i.MaterialCode == "VT-002");

        var rowVt001 = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.General && r.MaterialCode == "VT-001");
        var rowVt002 = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.General && r.MaterialCode == "VT-002");

        Assert.Equal(55m, invVt001.Qty);
        Assert.Equal(55m, rowVt001.ImportQty);
        Assert.Equal(0m, rowVt001.ExportQty);
        Assert.Equal(invVt001.Qty, rowVt001.ClosingQty);

        Assert.Equal(27m, invVt002.Qty);
        Assert.Equal(30m, rowVt002.ImportQty);
        Assert.Equal(3m, rowVt002.ExportQty);
        Assert.Equal(invVt002.Qty, rowVt002.ClosingQty);
    }

    [Fact]
    public async Task Sheet1_accounting_summary_records_direct_procurement_deduction_from_general_warehouse()
    {
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                TicketCode = "NK-DIR-01",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-DIR-01", MaterialCode = "VT-001", Quantity = 20m, UnitPrice = 100_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-DIR-02",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                IsDirectProcurement = true,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-DIR-02", MaterialCode = "VT-001", Quantity = 7m, UnitPrice = 100_000m }]
            });
        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var result = await reportService.GetAccountingSummaryAsync(
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));

        var generalRow = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.General && r.MaterialCode == "VT-001");
        Assert.Equal(20m, generalRow.ImportQty);
        Assert.Equal(7m, generalRow.ExportQty);
        Assert.Equal(13m, generalRow.ClosingQty);
    }

    [Fact]
    public async Task Project_fifo_unit_price_divides_by_export_kg_per_unit_to_avoid_double_multiplication()
    {
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-KG-01",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-KG-01",
                    MaterialCode = "VT-001",
                    Quantity = 5m,
                    KgPerUnit = 10m,
                    UnitPrice = 20_000m
                }
            ]
        });
        await _db.SaveChangesAsync();

        var fifoPrice = await _inventory.ComputeProjectFifoUnitPriceAsync(
            "DA-2026-001", "VT-001", 3m, exportKgPerUnit: 10m);
        Assert.Equal(20_000m, fifoPrice);

        var exportItem = new WarehouseTransactionItem
        {
            MaterialCode = "VT-001",
            Quantity = 3m,
            KgPerUnit = 10m,
            UnitPrice = fifoPrice
        };
        Assert.Equal(600_000m, exportItem.TotalAmount);
    }

    private ExportApplicationService CreateExportService()
    {
        var currentUser = new TestCurrentUser();
        var freezeGuard = new StocktakeFreezeGuard(_db);
        var imports = new ImportApplicationService(
            _db, _inventory, new FakeProjectBudgetService(), freezeGuard, currentUser,
            new PurchaseOrderReceiptService(_db, new FakePurchaseWarrantyService()),
            new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(),
            new FakeFileStorage(), new FakeActivityEventWriter());
        return new ExportApplicationService(
            _db, _inventory, freezeGuard, currentUser, new FakeWmsCatalogQueryService(), imports);
    }

    [Fact]
    public async Task Project_fifo_ignores_draft_pending_and_rejected_imports()
    {
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                TicketCode = "NK-DRAFT",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Draft,
                CreatedAt = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-DRAFT", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 9_999_999m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-PENDING",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Pending,
                CreatedAt = new DateTime(2026, 2, 2, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-PENDING", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 8_888_888m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-REJECTED",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Rejected,
                CreatedAt = new DateTime(2026, 2, 3, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-REJECTED", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 7_777_777m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-APPROVED",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-APPROVED", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 120_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "XK-PENDING",
                TransactionType = TransactionType.Export,
                ProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Pending,
                CreatedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "XK-PENDING", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 120_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-VT2-PENDING",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Pending,
                CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-VT2-PENDING", MaterialCode = "VT-002", Quantity = 10m, UnitPrice = 500_000m }]
            });
        await _db.SaveChangesAsync();

        var priceVt1 = await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-001", 5m);
        var priceVt2 = await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-002", 5m);

        Assert.Equal(120_000m, priceVt1);
        Assert.Equal(0m, priceVt2);
    }

    [Fact]
    public async Task Project_fifo_reuses_export_return_lot_and_unapprove_restores_lot()
    {
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                TicketCode = "NK-LOT-01",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-LOT-01", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-LOT-02",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-LOT-02", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 200_000m }]
            });
        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-2026-001",
            MaterialCode = "VT-001",
            ActualImportQty = 20m,
        });
        await _db.SaveChangesAsync();

        var exports = CreateExportService();
        CreateExportDto NewExport(string code, decimal qty) => new(
            VoucherCode: code,
            Date: "06/03/2026",
            SoCode: "SO-RET",
            Customer: "Công trình A",
            WarehouseId: WmsWarehouseIds.General,
            Items: [new ExportItemDto("VT-001", "VT-001", "Ống thép D50", qty, "cây")],
            Status: "pending",
            CreatedBy: "Kế toán Test",
            Note: "",
            Project: "DA-2026-001");

        // Approve XK-1 -> consumes Lot #1 (100k); next FIFO price becomes Lot #2 (200k)
        var xk1 = await exports.CreateAsync(NewExport("XK-RET-01", 10m));
        await exports.ApproveAsync(xk1.Id);
        Assert.Equal(200_000m, await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-001", 10m));

        // Unapprove XK-1 -> restores Lot #1 (100k) for the next export
        await exports.UnapproveAsync(xk1.Id);
        Assert.Equal(100_000m, await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-001", 10m));

        var xk2 = await exports.CreateAsync(NewExport("XK-RET-02", 10m));
        await exports.ApproveAsync(xk2.Id);
        var xk2Tx = await _db.WarehouseTransactions.Include(t => t.Items).SingleAsync(t => t.TicketCode == "XK-RET-02");
        Assert.Equal(100_000m, Assert.Single(xk2Tx.Items).UnitPrice);

        // Delete now-unneeded pending XK-1 so its planned hold is released, then add chronological ExportReturn (HT)
        await exports.DeleteAsync(xk1.Id, allowDraft: true, allowPending: true);
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "HT-LOT-01",
            TransactionType = TransactionType.ExportReturn,
            ProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "HT-LOT-01", MaterialCode = "VT-001", Quantity = 5m, UnitPrice = 100_000m }]
        });
        var projInv = await _db.ProjectInventories.SingleAsync(p => p.ProjectCode == "DA-2026-001" && p.MaterialCode == "VT-001");
        projInv.ReverseActualExport(5m);
        await _db.SaveChangesAsync();

        // Remaining lots: 10 @ 200k (NK-LOT-02, Mar 5) + 5 @ 100k (HT-LOT-01, Mar 10)
        // Approve XK-3 for 10 units -> consumes NK-LOT-02 @ 200k; next export of 5 units gets HT-LOT-01 @ 100k
        var xk3 = await exports.CreateAsync(NewExport("XK-RET-03", 10m));
        await exports.ApproveAsync(xk3.Id);
        var xk3Tx = await _db.WarehouseTransactions.Include(t => t.Items).SingleAsync(t => t.TicketCode == "XK-RET-03");
        Assert.Equal(200_000m, Assert.Single(xk3Tx.Items).UnitPrice);

        var htPrice = await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-001", 5m);
        Assert.Equal(100_000m, htPrice);
    }

    [Fact]
    public async Task Project_fifo_partial_lot_coverage_uses_remaining_lot_price()
    {
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-PART-01",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-2026-001",
            BeneficiaryProjectCode = "DA-2026-001",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
            Items = [new WarehouseTransactionItem { TicketCode = "NK-PART-01", MaterialCode = "VT-001", Quantity = 5m, UnitPrice = 100_000m }]
        });
        await _db.SaveChangesAsync();

        var fifoPrice = await _inventory.ComputeProjectFifoUnitPriceAsync("DA-2026-001", "VT-001", 8m);
        Assert.Equal(100_000m, fifoPrice);
    }

    [Fact]
    public async Task Sheet1_ignores_unapproved_transactions_and_unapproved_stocktakes_and_uses_approved_date()
    {
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                TicketCode = "NK-S1-DRAFT",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Draft,
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-S1-DRAFT", MaterialCode = "VT-001", Quantity = 100m, UnitPrice = 50_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-S1-PEND",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Pending,
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-S1-PEND", MaterialCode = "VT-001", Quantity = 100m, UnitPrice = 50_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-S1-REJ",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Rejected,
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-S1-REJ", MaterialCode = "VT-001", Quantity = 100m, UnitPrice = 50_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "XK-S1-PEND",
                TransactionType = TransactionType.Export,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Pending,
                CreatedAt = new DateTime(2026, 3, 12, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "XK-S1-PEND", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 50_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "XK-S1-REJ",
                TransactionType = TransactionType.Export,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Rejected,
                CreatedAt = new DateTime(2026, 3, 12, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "XK-S1-REJ", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 50_000m }]
            },
            // Created Feb 28, Approved Mar 2 -> must appear in March ImportQty (not March OpeningQty)
            new WarehouseTransaction
            {
                TicketCode = "NK-S1-MAR02",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                CreatedAt = new DateTime(2026, 2, 28, 8, 0, 0, DateTimeKind.Utc),
                ApprovedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-S1-MAR02", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
            });

        _db.Stocktakes.AddRange(
            new Stocktake
            {
                Id = "st-s1-pend",
                VoucherCode = "KK-S1-PEND",
                VoucherDate = new DateOnly(2026, 3, 10),
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Tester",
                Status = "pending",
                WarehouseId = WmsWarehouseIds.General,
                WarehouseName = "Vật tư chính",
                UpdatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new StocktakeItem { StocktakeId = "st-s1-pend", MaterialCode = "VT-001", Sku = "VT-001", Name = "Ống thép D50", SystemQty = 10m, ActualQty = 60m, Diff = 50m }]
            },
            new Stocktake
            {
                Id = "st-s1-canc",
                VoucherCode = "KK-S1-CANC",
                VoucherDate = new DateOnly(2026, 3, 10),
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Tester",
                Status = "cancelled",
                WarehouseId = WmsWarehouseIds.General,
                WarehouseName = "Vật tư chính",
                UpdatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new StocktakeItem { StocktakeId = "st-s1-canc", MaterialCode = "VT-001", Sku = "VT-001", Name = "Ống thép D50", SystemQty = 10m, ActualQty = 0m, Diff = -10m }]
            },
            new Stocktake
            {
                Id = "st-s1-del",
                VoucherCode = "KK-S1-DEL",
                VoucherDate = new DateOnly(2026, 3, 10),
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Tester",
                Status = "approved",
                WarehouseId = WmsWarehouseIds.General,
                WarehouseName = "Vật tư chính",
                UpdatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                DeletedAt = new DateTime(2026, 3, 11, 8, 0, 0, DateTimeKind.Utc),
                Items = [new StocktakeItem { StocktakeId = "st-s1-del", MaterialCode = "VT-001", Sku = "VT-001", Name = "Ống thép D50", SystemQty = 10m, ActualQty = 109m, Diff = 99m }]
            });
        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var result = await reportService.GetAccountingSummaryAsync(
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));

        var row = Assert.Single(result.Rows);
        Assert.Equal(WmsWarehouseIds.General, row.WarehouseId);
        Assert.Equal("VT-001", row.MaterialCode);
        Assert.Equal(0m, row.OpeningQty);
        Assert.Equal(0m, row.OpeningValue);
        Assert.Equal(10m, row.ImportQty);
        Assert.Equal(1_000_000m, row.ImportValue);
        Assert.Equal(0m, row.ExportQty);
        Assert.Equal(10m, row.ClosingQty);
        Assert.Equal(1_000_000m, row.ClosingValue);
    }

    [Fact]
    public async Task Sheet1_handles_inter_company_transfer_zero_closing_value_and_opening_only_period()
    {
        _db.WarehouseTransactions.AddRange(
            // VT-001: imported 10 @ 100k in wh-general, then transferred all 10 to wh-factory -> wh-general ClosingQty=0, ClosingValue=0
            new WarehouseTransaction
            {
                TicketCode = "NK-IC-01",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-IC-01", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "KC-IC-01",
                TransactionType = TransactionType.Transfer,
                FromWarehouseId = WmsWarehouseIds.General,
                ToWarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "KC-IC-01", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
            },
            // VT-002: opening stock from Feb with 0 movements in March -> must still appear in March with OpeningQty == ClosingQty
            new WarehouseTransaction
            {
                TicketCode = "NK-OPEN-ONLY",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 2, 10, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 2, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-OPEN-ONLY", MaterialCode = "VT-002", Quantity = 7m, UnitPrice = 50_000m }]
            });
        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var result = await reportService.GetAccountingSummaryAsync(
            new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));

        var genVt1 = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.General && r.MaterialCode == "VT-001");
        Assert.Equal(10m, genVt1.ImportQty);
        Assert.Equal(10m, genVt1.ExportQty);
        Assert.Equal(0m, genVt1.ClosingQty);
        Assert.Equal(0m, genVt1.ClosingValue);

        var facVt1 = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.Factory && r.MaterialCode == "VT-001");
        Assert.Equal(10m, facVt1.ImportQty);
        Assert.Equal(1_000_000m, facVt1.ImportValue);
        Assert.Equal(0m, facVt1.ExportQty);
        Assert.Equal(10m, facVt1.ClosingQty);
        Assert.Equal(1_000_000m, facVt1.ClosingValue);

        var genVt2 = Assert.Single(result.Rows, r => r.WarehouseId == WmsWarehouseIds.General && r.MaterialCode == "VT-002");
        Assert.Equal(7m, genVt2.OpeningQty);
        Assert.Equal(350_000m, genVt2.OpeningValue);
        Assert.Equal(0m, genVt2.ImportQty);
        Assert.Equal(0m, genVt2.ExportQty);
        Assert.Equal(7m, genVt2.ClosingQty);
        Assert.Equal(350_000m, genVt2.ClosingValue);
    }

    [Fact]
    public async Task Sheet2_and_Sheet3_linked_direct_nk_xk_does_not_double_count_and_factory_direct_issue_syncs_all_sheets()
    {
        _db.WarehouseTransactions.AddRange(
            // Paired direct procurement NK + linked XK (must count Import once & Export once)
            new WarehouseTransaction
            {
                TicketCode = "NK-LINK-01",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                IsDirectProcurement = true,
                LinkedTicketCode = "XK-LINK-01",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-LINK-01", MaterialCode = "VT-001", Quantity = 6m, UnitPrice = 100_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "XK-LINK-01",
                TransactionType = TransactionType.Export,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                IsDirectProcurement = true,
                LinkedTicketCode = "NK-LINK-01",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "XK-LINK-01", MaterialCode = "VT-001", Quantity = 6m, UnitPrice = 100_000m }]
            },
            // Factory warehouse import + IsFactoryDirectIssue transfer (wh-factory -> DA-2026-001)
            new WarehouseTransaction
            {
                TicketCode = "NK-FAC-01",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.Factory,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-FAC-01", MaterialCode = "VT-002", Quantity = 10m, UnitPrice = 80_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "KC-FAC-DIR",
                TransactionType = TransactionType.Transfer,
                FromWarehouseId = WmsWarehouseIds.Factory,
                ToWarehouseId = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                IsFactoryDirectIssue = true,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "KC-FAC-DIR", MaterialCode = "VT-002", Quantity = 4m, UnitPrice = 80_000m }]
            });
        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var from = new DateOnly(2026, 3, 1);
        var to = new DateOnly(2026, 3, 31);

        // Sheet 1: wh-factory deducted by KC-FAC-DIR
        var sheet1 = await reportService.GetAccountingSummaryAsync(from, to);
        var facRow = Assert.Single(sheet1.Rows, r => r.WarehouseId == WmsWarehouseIds.Factory && r.MaterialCode == "VT-002");
        Assert.Equal(10m, facRow.ImportQty);
        Assert.Equal(4m, facRow.ExportQty);
        Assert.Equal(6m, facRow.ClosingQty);

        // Sheet 2: no double count on linked direct NK/XK; factory direct issue appears as direct (both import & export)
        var sheet2 = await reportService.GetProjectXntSummaryAsync(from, to, "DA-2026-001", null);
        var vt1Row = Assert.Single(sheet2, r => r.MaterialCode == "VT-001");
        Assert.Equal("direct", vt1Row.SourceType);
        Assert.Equal(6m, vt1Row.ImportQty);
        Assert.Equal(6m, vt1Row.ExportQty);
        Assert.Equal(0m, vt1Row.ClosingQty);

        var vt2Row = Assert.Single(sheet2, r => r.MaterialCode == "VT-002");
        Assert.Equal("direct", vt2Row.SourceType);
        Assert.Equal(4m, vt2Row.ImportQty);
        Assert.Equal(4m, vt2Row.ExportQty);
        Assert.Equal(0m, vt2Row.ClosingQty);

        // Sheet 3
        var sheet3 = await reportService.GetProjectXntDetailAsync(from, to, "DA-2026-001", null);
        var nkDetail = Assert.Single(sheet3, d => d.TicketCode == "NK-LINK-01");
        Assert.Equal(6m, nkDetail.ImportQty);
        Assert.Equal(0m, nkDetail.ExportQty);

        var xkDetail = Assert.Single(sheet3, d => d.TicketCode == "XK-LINK-01");
        Assert.Equal(0m, xkDetail.ImportQty);
        Assert.Equal(6m, xkDetail.ExportQty);

        var facDetail = Assert.Single(sheet3, d => d.TicketCode == "KC-FAC-DIR");
        Assert.Equal("direct", facDetail.SourceType);
        Assert.Equal(4m, facDetail.ImportQty);
        Assert.Equal(4m, facDetail.ExportQty);
    }

    [Fact]
    public async Task Sheet2_inter_project_transfer_sets_import_and_export_warehouse_names_and_filters_cleanly()
    {
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                TicketCode = "KC-PROJ-01",
                TransactionType = TransactionType.Transfer,
                FromWarehouseId = "DA-2026-001",
                ToWarehouseId = "DA-2026-002",
                BeneficiaryProjectCode = "DA-2026-002",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "KC-PROJ-01", MaterialCode = "VT-001", Quantity = 5m, UnitPrice = 100_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-PROJ-DIR",
                TransactionType = TransactionType.Import,
                ProjectCode = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                IsDirectProcurement = true,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 12, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 12, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-PROJ-DIR", MaterialCode = "VT-002", Quantity = 3m, UnitPrice = 50_000m }]
            });
        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var from = new DateOnly(2026, 3, 1);
        var to = new DateOnly(2026, 3, 31);

        var allRows = await reportService.GetProjectXntSummaryAsync(from, to, null, null);
        var srcProjRow = Assert.Single(allRows, r => r.ProjectCode == "DA-2026-001" && r.MaterialCode == "VT-001");
        Assert.Equal(5m, srcProjRow.ExportQty);
        Assert.Equal("Nhà máy B", srcProjRow.ExportWarehouseName);

        var dstProjRow = Assert.Single(allRows, r => r.ProjectCode == "DA-2026-002" && r.MaterialCode == "VT-001");
        Assert.Equal(5m, dstProjRow.ImportQty);
        Assert.Equal("Nhà máy A", dstProjRow.ImportWarehouseName);

        var directOnly = await reportService.GetProjectXntSummaryAsync(from, to, null, "direct");
        var directRow = Assert.Single(directOnly);
        Assert.Equal("direct", directRow.SourceType);
        Assert.Equal("VT-002", directRow.MaterialCode);

        var nonexistent = await reportService.GetProjectXntSummaryAsync(from, to, "DA-NONEXISTENT", null);
        Assert.Empty(nonexistent);
    }

    [Fact]
    public async Task Accounting_workbook_with_prices_includes_all_value_columns_across_3_sheets()
    {
        _db.WarehouseTransactions.AddRange(
            // Sheet 1: wh-general import + export (transfer to DA-2026-001)
            new WarehouseTransaction
            {
                TicketCode = "NK-WB-01",
                TransactionType = TransactionType.Import,
                WarehouseId = WmsWarehouseIds.General,
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "NK-WB-01", MaterialCode = "VT-001", Quantity = 10m, UnitPrice = 100_000m }]
            },
            new WarehouseTransaction
            {
                TicketCode = "KC-WB-01",
                TransactionType = TransactionType.Transfer,
                FromWarehouseId = WmsWarehouseIds.General,
                ToWarehouseId = "DA-2026-001",
                BeneficiaryProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 5, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "KC-WB-01", MaterialCode = "VT-001", Quantity = 4m, UnitPrice = 100_000m }]
            },
            // Project export on Sheet 2 & Sheet 3
            new WarehouseTransaction
            {
                TicketCode = "XK-WB-01",
                TransactionType = TransactionType.Export,
                ProjectCode = "DA-2026-001",
                ApprovalStatus = ApprovalStatus.Approved,
                ApprovedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = new DateTime(2026, 3, 10, 8, 0, 0, DateTimeKind.Utc),
                Items = [new WarehouseTransactionItem { TicketCode = "XK-WB-01", MaterialCode = "VT-001", Quantity = 2m, UnitPrice = 100_000m }]
            });
        await _db.SaveChangesAsync();

        var reportService = new WmsReportService(_db);
        var from = new DateOnly(2026, 3, 1);
        var to = new DateOnly(2026, 3, 31);

        var s1Dto = await reportService.GetAccountingSummaryAsync(from, to);
        var s2Dto = await reportService.GetProjectXntSummaryAsync(from, to, null, null);
        var s3Dto = await reportService.GetProjectXntDetailAsync(from, to, null, null);

        var bytes = reportService.BuildAccountingWorkbook(s1Dto, s2Dto, s3Dto, includeValues: true);
        using var wb = new XLWorkbook(new MemoryStream(bytes));

        var s1 = wb.Worksheet("TỔNG HỢP TỒN KHO");
        var s2 = wb.Worksheet("TỔNG XUẤT NHẬP TỒN DỰ ÁN");
        var s3 = wb.Worksheet("CHI TIẾT XUẤT NHẬP TỒN DỰ ÁN");

        var s1Headers = s1.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        var s2Headers = s2.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        var s3Headers = s3.Row(1).CellsUsed().Select(c => c.GetString()).ToList();

        Assert.Contains("Giá trị nhập", s1Headers);
        Assert.Contains("Giá trị xuất", s1Headers);
        Assert.Contains("Giá trị cuối kỳ", s1Headers);

        Assert.Contains("Giá trị nhập", s2Headers);
        Assert.Contains("Giá trị xuất", s2Headers);
        Assert.Contains("Giá trị cuối kỳ", s2Headers);

        Assert.Contains("Đơn giá nhập", s3Headers);
        Assert.Contains("Thành tiền nhập", s3Headers);
        Assert.Contains("Đơn giá xuất", s3Headers);
        Assert.Contains("Thành tiền xuất", s3Headers);

        // Verify numeric cells match DTOs
        var s1Row = Assert.Single(s1Dto.Rows);
        Assert.Equal(s1Row.ImportValue, s1.Cell(2, s1Headers.IndexOf("Giá trị nhập") + 1).GetValue<decimal>());
        Assert.Equal(s1Row.ExportValue, s1.Cell(2, s1Headers.IndexOf("Giá trị xuất") + 1).GetValue<decimal>());
        Assert.Equal(s1Row.ClosingValue, s1.Cell(2, s1Headers.IndexOf("Giá trị cuối kỳ") + 1).GetValue<decimal>());

        var s2Row = Assert.Single(s2Dto);
        Assert.Equal(s2Row.ImportValue, s2.Cell(2, s2Headers.IndexOf("Giá trị nhập") + 1).GetValue<decimal>());
        Assert.Equal(s2Row.ExportValue, s2.Cell(2, s2Headers.IndexOf("Giá trị xuất") + 1).GetValue<decimal>());

        var exportDetailIdx = s3Dto.ToList().FindIndex(d => d.TicketCode == "XK-WB-01");
        Assert.True(exportDetailIdx >= 0);
        var exportDetail = s3Dto[exportDetailIdx];
        Assert.Equal(exportDetail.ExportUnitPrice, s3.Cell(exportDetailIdx + 2, s3Headers.IndexOf("Đơn giá xuất") + 1).GetValue<decimal>());
        Assert.Equal(exportDetail.ExportAmount, s3.Cell(exportDetailIdx + 2, s3Headers.IndexOf("Thành tiền xuất") + 1).GetValue<decimal>());
    }

    [Fact]
    public async Task Company_stocktake_wh_factory_happy_path_and_unhappy_validation_guards()
    {
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.Factory,
            MaterialCode = "VT-001",
            Qty = 20m,
        });
        await _db.SaveChangesAsync();

        var currentUser = new TestCurrentUser();
        var projectAccess = new ProjectWarehouseAccessService(_db, currentUser);
        var stocktakeService = new StocktakeApplicationService(_db, _inventory);
        var stocktakeController = new StocktakesController(_db, currentUser, projectAccess, stocktakeService, _inventory)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices: true) }
            }
        };
        var stockController = new StockController(_db, _inventory, currentUser);

        // Happy: Create + Approve + Unapprove on wh-factory
        var createResult = Assert.IsType<OkObjectResult>((await stocktakeController.Create(new CreateStocktakeDto(
            VoucherCode: null,
            Date: "2026-03-20",
            CreatedBy: "Kế toán Test",
            Status: "pending",
            WarehouseId: WmsWarehouseIds.Factory,
            WarehouseName: "Kho vật tư phụ",
            Condition: "counting",
            IsFrozen: false,
            Note: "Kiểm kê kho nhà máy",
            Items: [new StocktakeItemDto("VT-001", "VT-001", "Ống thép D50", 0m, 25m, 0m, null)]
        ), CancellationToken.None)).Result);
        var created = Assert.IsType<StocktakeDto>(createResult.Value);
        Assert.Equal(WmsWarehouseIds.Factory, created.WarehouseId);
        Assert.Equal(20m, created.Items[0].SystemQty);
        Assert.Equal(5m, created.Items[0].Diff);

        // Unhappy 3b (pending unapprove): unapproving a pending stocktake throws DomainRuleException
        await Assert.ThrowsAsync<DomainRuleException>(() => stocktakeService.UnapproveAsync(created.Id));

        var approveResult = Assert.IsType<OkObjectResult>((await stocktakeController.Approve(created.Id, CancellationToken.None)).Result);
        Assert.Equal("approved", Assert.IsType<StocktakeDto>(approveResult.Value).Status);
        var invAfterApprove = await _db.WarehouseInventories.SingleAsync(i => i.WarehouseId == WmsWarehouseIds.Factory && i.MaterialCode == "VT-001");
        Assert.Equal(25m, invAfterApprove.Qty);

        // Unhappy 3a (double approve): approving an already approved stocktake throws DomainRuleException
        await Assert.ThrowsAsync<DomainRuleException>(() => stocktakeService.ApproveAsync(created.Id));

        var unapproveResult = Assert.IsType<OkObjectResult>((await stocktakeController.Unapprove(created.Id, CancellationToken.None)).Result);
        Assert.Equal("pending", Assert.IsType<StocktakeDto>(unapproveResult.Value).Status);
        var invAfterUnapprove = await _db.WarehouseInventories.SingleAsync(i => i.WarehouseId == WmsWarehouseIds.Factory && i.MaterialCode == "VT-001");
        Assert.Equal(20m, invAfterUnapprove.Qty);

        // Unhappy 1: non-company warehouse on GET /api/stock/warehouse/{id} returns BadRequestObjectResult
        var nonCompanyResult = await stockController.GetWarehouseStock("DA-2026-001", CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(nonCompanyResult.Result);

        // Unhappy 2: stale snapshot -> WarehouseInventories.Qty changes between create (20) and approve (18)
        invAfterUnapprove.Qty = 18m;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainRuleException>(() => stocktakeService.ApproveAsync(created.Id));

        // Unhappy 3c: negative ActualQty -> BadRequestObjectResult
        var negResult = await stocktakeController.Create(new CreateStocktakeDto(
            VoucherCode: null,
            Date: "2026-03-21",
            CreatedBy: "Kế toán Test",
            Status: "pending",
            WarehouseId: WmsWarehouseIds.Factory,
            WarehouseName: "Kho vật tư phụ",
            Condition: "counting",
            IsFrozen: false,
            Note: "",
            Items: [new StocktakeItemDto("VT-001", "VT-001", "Ống thép D50", 0m, -1m, 0m, null)]
        ), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(negResult.Result);

        // Unhappy 3d: duplicate MaterialCode -> BadRequestObjectResult
        var dupResult = await stocktakeController.Create(new CreateStocktakeDto(
            VoucherCode: null,
            Date: "2026-03-21",
            CreatedBy: "Kế toán Test",
            Status: "pending",
            WarehouseId: WmsWarehouseIds.Factory,
            WarehouseName: "Kho vật tư phụ",
            Condition: "counting",
            IsFrozen: false,
            Note: "",
            Items:
            [
                new StocktakeItemDto("VT-001", "VT-001", "Ống thép D50", 0m, 10m, 0m, null),
                new StocktakeItemDto("VT-001", "VT-001", "Ống thép D50", 0m, 12m, 0m, null)
            ]
        ), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(dupResult.Result);
    }
}
