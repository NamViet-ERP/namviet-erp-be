using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Warehouse;

public class WarehousesControllerTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly WmsCatalogQueryService _catalog;
    private readonly WarehousesController _controller;

    public WarehousesControllerTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new WarehouseDbContext(options);
        _catalog = new WmsCatalogQueryService(_db);
        _controller = new WarehousesController(_db, _catalog)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.Role, RolePermissionTemplates.AdminRole)],
                        "Test"))
                }
            }
        };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task List_returns_batch_totals_for_multiple_warehouses()
    {
        _db.WmsWarehouses.AddRange(
            new WmsWarehouse { Id = "WH-1", Code = "KHO-1", Name = "Kho 1", Status = "active" },
            new WmsWarehouse { Id = "WH-2", Code = "KHO-2", Name = "Kho 2", Status = "active" },
            new WmsWarehouse { Id = "WH-3", Code = "KHO-3", Name = "Kho 3", Status = "active" });

        _db.WarehouseInventories.AddRange(
            new WarehouseInventory { WarehouseId = "WH-1", MaterialCode = "MAT-A", Qty = 10m },
            new WarehouseInventory { WarehouseId = "WH-1", MaterialCode = "MAT-B", Qty = 5m },
            new WarehouseInventory { WarehouseId = "WH-2", MaterialCode = "MAT-A", Qty = 4m });

        var tx = new WarehouseTransaction
        {
            TicketCode = "NK-2026-001",
            TransactionType = TransactionType.Import,
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            WarehouseId = "WH-1",
            Items =
            [
                new WarehouseTransactionItem { MaterialCode = "MAT-A", Quantity = 10m, UnitPrice = 100_000m },
                new WarehouseTransactionItem { MaterialCode = "MAT-B", Quantity = 5m, UnitPrice = 200_000m },
            ],
        };
        _db.WarehouseTransactions.Add(tx);
        await _db.SaveChangesAsync();

        var actionResult = await _controller.List(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dtos = Assert.IsAssignableFrom<List<WarehouseDto>>(ok.Value);

        Assert.Equal(3, dtos.Count);

        var wh1 = dtos.Single(d => d.Id == "WH-1");
        Assert.Equal(15, wh1.TotalStock);
        Assert.Equal(2_000_000m, wh1.TotalValue);

        var wh2 = dtos.Single(d => d.Id == "WH-2");
        Assert.Equal(4, wh2.TotalStock);
        Assert.Equal(400_000m, wh2.TotalValue);

        var wh3 = dtos.Single(d => d.Id == "WH-3");
        Assert.Equal(0, wh3.TotalStock);
        Assert.Equal(0m, wh3.TotalValue);
    }

    [Fact]
    public async Task Delete_returns_Conflict_when_warehouse_has_positive_inventory()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse { Id = "WH-INV", Code = "KHO-INV", Name = "Kho có tồn" });
        _db.WarehouseInventories.Add(new WarehouseInventory { WarehouseId = "WH-INV", MaterialCode = "MAT-1", Qty = 2m });
        await _db.SaveChangesAsync();

        var result = await _controller.Delete("WH-INV", CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("tồn kho", conflict.Value?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);

        var wh = await _db.WmsWarehouses.IgnoreQueryFilters().SingleAsync(w => w.Id == "WH-INV");
        Assert.Null(wh.DeletedAt);
    }

    [Fact]
    public async Task Delete_returns_Conflict_when_warehouse_has_transactions()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse { Id = "WH-TX", Code = "KHO-TX", Name = "Kho có chứng từ" });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "XK-WH-001",
            TransactionType = TransactionType.Export,
            FromWarehouseId = "WH-TX",
        });
        await _db.SaveChangesAsync();

        var result = await _controller.Delete("WH-TX", CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("chứng từ", conflict.Value?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);

        var wh = await _db.WmsWarehouses.IgnoreQueryFilters().SingleAsync(w => w.Id == "WH-TX");
        Assert.Null(wh.DeletedAt);
    }

    [Fact]
    public async Task Delete_returns_Conflict_when_warehouse_has_stocktakes()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse { Id = "WH-ST", Code = "KHO-ST", Name = "Kho có kiểm kê" });
        _db.Stocktakes.Add(new Stocktake
        {
            Id = "st-001",
            VoucherCode = "KK-001",
            WarehouseId = "WH-ST",
            WarehouseName = "Kho có kiểm kê",
        });
        await _db.SaveChangesAsync();

        var result = await _controller.Delete("WH-ST", CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("kiểm kê", conflict.Value?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);

        var wh = await _db.WmsWarehouses.IgnoreQueryFilters().SingleAsync(w => w.Id == "WH-ST");
        Assert.Null(wh.DeletedAt);
    }

    [Fact]
    public async Task Delete_returns_Conflict_when_warehouse_has_assigned_keepers()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse { Id = "WH-KP", Code = "KHO-KP", Name = "Kho có thủ kho" });
        _db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "KHO-KP",
            UserId = Guid.NewGuid(),
            DisplayName = "Nguyễn Văn A",
        });
        await _db.SaveChangesAsync();

        var result = await _controller.Delete("WH-KP", CancellationToken.None);
        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("thủ kho", conflict.Value?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);

        var wh = await _db.WmsWarehouses.IgnoreQueryFilters().SingleAsync(w => w.Id == "WH-KP");
        Assert.Null(wh.DeletedAt);
    }

    [Fact]
    public async Task Delete_succeeds_when_warehouse_has_only_zero_qty_inventory_and_no_references()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse { Id = "WH-EMPTY", Code = "KHO-EMPTY", Name = "Kho trống" });
        _db.WarehouseInventories.Add(new WarehouseInventory { WarehouseId = "WH-EMPTY", MaterialCode = "MAT-1", Qty = 0m });
        await _db.SaveChangesAsync();

        var result = await _controller.Delete("WH-EMPTY", CancellationToken.None);
        Assert.IsType<NoContentResult>(result);

        var wh = await _db.WmsWarehouses.IgnoreQueryFilters().SingleAsync(w => w.Id == "WH-EMPTY");
        Assert.NotNull(wh.DeletedAt);
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("closed")]
    [InlineData("INACTIVE")]
    public async Task Update_returns_Conflict_when_closing_warehouse_with_positive_stock(string targetStatus)
    {
        _db.WmsWarehouses.Add(new WmsWarehouse { Id = "WH-CLOSE", Code = "KHO-CLOSE", Name = "Kho đóng", Status = "active" });
        _db.WarehouseInventories.Add(new WarehouseInventory { WarehouseId = "WH-CLOSE", MaterialCode = "MAT-1", Qty = 3m });
        await _db.SaveChangesAsync();

        var dto = new UpdateWarehouseDto(null, null, null, null, null, null, targetStatus);
        var result = await _controller.Update("WH-CLOSE", dto, CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Contains("tồn kho", conflict.Value?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);

        var wh = await _db.WmsWarehouses.SingleAsync(w => w.Id == "WH-CLOSE");
        Assert.Equal("active", wh.Status);
    }

    [Fact]
    public async Task Update_allows_closing_warehouse_when_stock_is_zero()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse { Id = "WH-CLOSE-OK", Code = "KHO-CLOSE-OK", Name = "Kho đóng OK", Status = "active" });
        _db.WarehouseInventories.Add(new WarehouseInventory { WarehouseId = "WH-CLOSE-OK", MaterialCode = "MAT-1", Qty = 0m });
        await _db.SaveChangesAsync();

        var dto = new UpdateWarehouseDto(null, null, null, null, null, null, "inactive");
        var result = await _controller.Update("WH-CLOSE-OK", dto, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var updated = Assert.IsType<WarehouseDto>(ok.Value);
        Assert.Equal("inactive", updated.Status);
    }
}
