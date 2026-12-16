using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Warehouse;

public class WarehouseAccountingAndFifoTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly InventoryDomainService _inventory;

    public WarehouseAccountingAndFifoTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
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
            WarehouseId = WmsWarehouseIds.General,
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
}
