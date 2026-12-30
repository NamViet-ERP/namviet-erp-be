using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Tests.Warehouse;

public sealed class WmsReportStocktakeRegressionTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly WmsReportService _reports;

    public WmsReportStocktakeRegressionTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"wms-rpt-st-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _reports = new WmsReportService(_db);

        _db.WmsSettings.AddRange(
            new WmsSetting { Key = WmsSettingsKeys.GeneralWarehouseId, Value = WmsWarehouseIds.General },
            new WmsSetting { Key = WmsSettingsKeys.FactoryWarehouseId, Value = WmsWarehouseIds.Factory });
        _db.WmsWarehouses.AddRange(
            new WmsWarehouse { Id = WmsWarehouseIds.General, Code = "KHO-TONG", Name = "Kho tồn", Group = "Kho công ty", Status = "active" },
            new WmsWarehouse { Id = WmsWarehouseIds.Factory, Code = "KHO-FAC", Name = "Kho vật tư phụ", Group = "Kho công ty", Status = "active" });
        _db.Projects.AddRange(
            new Project { ProjectCode = "DA-ST-1", ProjectName = "Dự án Kiểm kê 1", PmName = "PM", StartDate = new DateOnly(2026, 1, 1), Status = ProjectStatus.Active },
            new Project { ProjectCode = "DA-ST-2", ProjectName = "Dự án Kiểm kê 2", PmName = "PM", StartDate = new DateOnly(2026, 1, 1), Status = ProjectStatus.Active });
        _db.Materials.Add(new Material { MaterialCode = "VT-THEP-01", MaterialName = "Thép tấm", Unit = "Tấm", IsActive = true });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task Sheet1_CompanyStocktakePositiveAndNegativeDiff_PreservesWacAndValuesOpeningDiffProperly()
    {
        // Opening import: 10 Tấm @ 20_000 * 50 kg/đvt = 1_000_000/Tấm -> total 10_000_000
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-GEN-OPEN",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-GEN-OPEN",
                    MaterialCode = "VT-THEP-01",
                    Quantity = 10m,
                    KgPerUnit = 50m,
                    UnitPrice = 20_000m,
                }
            ],
        });

        // Opening stocktake negative diff (-2) + In-period stocktake positive diff (+5)
        _db.Stocktakes.AddRange(
            new Stocktake
            {
                Id = "st-open-neg",
                VoucherCode = "KK-OPEN-1",
                Status = "approved",
                WarehouseId = WmsWarehouseIds.General,
                WarehouseName = "Kho tồn",
                CreatedByName = "Thủ kho",
                UpdatedAt = new DateTime(2026, 11, 25, 8, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new StocktakeItem
                    {
                        StocktakeId = "st-open-neg",
                        MaterialCode = "VT-THEP-01",
                        Sku = "VT-THEP-01",
                        Name = "Thép tấm",
                        SystemQty = 10m,
                        ActualQty = 8m,
                        Diff = -2m,
                    }
                ],
            },
            new Stocktake
            {
                Id = "st-period-pos",
                VoucherCode = "KK-PER-1",
                Status = "approved",
                WarehouseId = WmsWarehouseIds.General,
                WarehouseName = "Kho tồn",
                CreatedByName = "Thủ kho",
                UpdatedAt = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new StocktakeItem
                    {
                        StocktakeId = "st-period-pos",
                        MaterialCode = "VT-THEP-01",
                        Sku = "VT-THEP-01",
                        Name = "Thép tấm",
                        SystemQty = 8m,
                        ActualQty = 13m,
                        Diff = 5m,
                    }
                ],
            });

        // In-period export 3 units
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "KC-OUT-1",
            TransactionType = TransactionType.Transfer,
            FromWarehouseId = WmsWarehouseIds.General,
            ToWarehouseId = "DA-ST-1",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "KC-OUT-1",
                    MaterialCode = "VT-THEP-01",
                    Quantity = 3m,
                    KgPerUnit = 50m,
                    UnitPrice = 20_000m,
                }
            ],
        });
        await _db.SaveChangesAsync();

        var summary = await _reports.GetAccountingSummaryAsync(
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 31));

        var row = Assert.Single(summary.Rows, r => r.WarehouseId == WmsWarehouseIds.General && r.MaterialCode == "VT-THEP-01");
        // Opening: 10 - 2 = 8 @ 1,000,000 = 8,000,000
        Assert.Equal(8m, row.OpeningQty);
        Assert.Equal(8_000_000m, row.OpeningValue);
        // Period import from stocktake +5 @ 1,000,000 = 5,000,000 (WAC preserved at 1,000,000!)
        Assert.Equal(5m, row.ImportQty);
        Assert.Equal(5_000_000m, row.ImportValue);
        // Period export 3 @ 1,000,000 = 3,000,000 -> Closing 10 @ 10,000,000
        Assert.Equal(3m, row.ExportQty);
        Assert.Equal(3_000_000m, row.ExportValue);
        Assert.Equal(10m, row.ClosingQty);
        Assert.Equal(10_000_000m, row.ClosingValue);
    }

    [Fact]
    public async Task Sheet2And3_IncludeApprovedProjectStocktakesWithUnitCost_AndRespectFilters()
    {
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-DA1-COST",
            TransactionType = TransactionType.Import,
            WarehouseId = "DA-ST-1",
            ProjectCode = "DA-ST-1",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-DA1-COST",
                    MaterialCode = "VT-THEP-01",
                    Quantity = 10m,
                    UnitPrice = 500_000m,
                }
            ],
        });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-GEN-FB",
            TransactionType = TransactionType.Import,
            WarehouseId = WmsWarehouseIds.General,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            CreatedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-GEN-FB",
                    MaterialCode = "VT-THEP-01",
                    Quantity = 10m,
                    UnitPrice = 400_000m,
                }
            ],
        });

        _db.Stocktakes.AddRange(
            new Stocktake
            {
                Id = "st-proj1",
                VoucherCode = "KK-DA1-01",
                Status = "approved",
                WarehouseId = "DA-ST-1",
                WarehouseName = "Dự án Kiểm kê 1",
                CreatedByName = "Nguyễn Văn Kiểm",
                UpdatedAt = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new StocktakeItem
                    {
                        StocktakeId = "st-proj1",
                        MaterialCode = "VT-THEP-01",
                        Sku = "VT-THEP-01",
                        Name = "Thép tấm",
                        SystemQty = 10m,
                        ActualQty = 7m,
                        Diff = -3m,
                    }
                ],
            },
            new Stocktake
            {
                Id = "st-proj2-pending",
                VoucherCode = "KK-DA2-PEND",
                Status = "pending",
                WarehouseId = "DA-ST-2",
                WarehouseName = "Dự án Kiểm kê 2",
                CreatedByName = "Admin",
                UpdatedAt = new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc),
                Items =
                [
                    new StocktakeItem
                    {
                        StocktakeId = "st-proj2-pending",
                        MaterialCode = "VT-THEP-01",
                        Sku = "VT-THEP-01",
                        Name = "Thép tấm",
                        SystemQty = 0m,
                        ActualQty = 5m,
                        Diff = 5m,
                    }
                ],
            });
        await _db.SaveChangesAsync();

        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 31);

        var summaryRows = await _reports.GetProjectXntSummaryAsync(from, to, "DA-ST-1", "warehouse");
        var sumRow = Assert.Single(summaryRows);
        Assert.Equal(10m, sumRow.ImportQty);
        Assert.Equal(3m, sumRow.ExportQty);
        Assert.Equal(1_500_000m, sumRow.ExportValue);
        Assert.Equal(7m, sumRow.ClosingQty);
        Assert.Equal(3_500_000m, sumRow.ClosingValue);
        Assert.Contains("Kiểm kê kho dự án", sumRow.ExportWarehouseName);

        var detailRows = await _reports.GetProjectXntDetailAsync(from, to, "DA-ST-1", "warehouse");
        var stDetail = Assert.Single(detailRows, d => d.TicketCode == "KK-DA1-01");
        Assert.Equal("Kiểm kê kho dự án", stDetail.WarehouseName);
        Assert.Equal("warehouse", stDetail.SourceType);
        Assert.Equal(3m, stDetail.ExportQty);
        Assert.Equal(500_000m, stDetail.ExportUnitPrice);
        Assert.Equal(1_500_000m, stDetail.ExportAmount);
        Assert.Equal("Nguyễn Văn Kiểm", stDetail.CreatedBy);

        // Filtered out when sourceType = "direct" or different projectCode
        Assert.Empty(await _reports.GetProjectXntDetailAsync(from, to, "DA-ST-1", "direct"));
        Assert.Empty(await _reports.GetProjectXntDetailAsync(from, to, "DA-ST-2", null));
    }
}
