using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/purchasing/price-book")]
[Authorize]
public class PurchasePriceBookController(
    IPurchasePriceBookService priceBook,
    IPriceBookMarkupSettingsService markupSettings,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null) : ControllerBase
{
    [HttpGet("items")]
    [RequirePermission("purchasing.pricebook.items.view")]
    public async Task<ActionResult<IReadOnlyList<PriceBookItemDto>>> Items(
        [FromQuery] string? search,
        [FromQuery] int? categoryId,
        [FromQuery] DateOnly? fromDate,
        [FromQuery] DateOnly? toDate,
        CancellationToken ct) =>
        Ok(await priceBook.ListItemsAsync(search, categoryId, fromDate, toDate, ct));

    [HttpGet("items/{code}")]
    [RequirePermission("purchasing.pricebook.items.view")]
    public async Task<ActionResult<PriceBookItemDetailDto>> Item(string code, CancellationToken ct)
    {
        var row = await priceBook.GetItemAsync(code, ct);
        return row is null ? NotFound() : Ok(row);
    }

    [HttpGet("item")]
    [RequirePermission("purchasing.pricebook.items.view")]
    public async Task<ActionResult<PriceBookItemDetailDto>> ItemByQuery(
        [FromQuery] string code,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
            return BadRequest("Mã vật tư không được để trống.");

        var row = await priceBook.GetItemAsync(code, ct);
        return row is null ? NotFound() : Ok(row);
    }

    [HttpGet("matrix")]
    [RequirePermission("purchasing.pricebook.matrix.view")]
    public async Task<ActionResult<PriceBookMatrixDto>> Matrix(
        [FromQuery] int categoryId, CancellationToken ct)
    {
        try
        {
            return Ok(await priceBook.MatrixAsync(categoryId, ct));
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpGet("categories")]
    [RequirePermission("purchasing.pricebook.groups.view")]
    public async Task<ActionResult<IReadOnlyList<PriceBookCategoryRowDto>>> Categories(CancellationToken ct) =>
        Ok(await priceBook.CategoriesAsync(ct));

    [HttpGet("margins")]
    [RequirePermission("purchasing.pricebook.margins.view")]
    public async Task<ActionResult<IReadOnlyList<PriceBookMarginRowDto>>> Margins(CancellationToken ct) =>
        Ok(await priceBook.MarginsAsync(ct));

    [HttpPost("sell-prices")]
    [RequirePermission("purchasing.pricebook.update")]
    public async Task<ActionResult<PurchaseSellPriceDto>> UpsertSellPrice(
        [FromBody] UpsertPurchaseSellPriceRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await priceBook.UpsertSellPriceAsync(request, ct));
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpGet("estimates")]
    [RequirePermission("purchasing.pricebook.estimates.view")]
    public async Task<ActionResult<IReadOnlyList<PriceBookEstimateRowDto>>> Estimates(CancellationToken ct) =>
        Ok(await priceBook.EstimatesAsync(ct));

    [HttpPost("estimate-prices")]
    [RequirePermission("purchasing.pricebook.update")]
    public async Task<ActionResult<PurchaseItemEstimatePriceDto>> UpsertEstimatePrice(
        [FromBody] UpsertPurchaseItemEstimatePriceRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await priceBook.UpsertEstimatePriceAsync(request, ct));
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpGet("/api/purchasing/markup-settings")]
    [RequirePermission("purchasing.pricebook.view")]
    public async Task<ActionResult<PriceBookMarkupSettingsDto>> GetMarkupSettings(CancellationToken ct) =>
        Ok(await markupSettings.GetAsync(ct));

    [HttpPut("/api/purchasing/markup-settings")]
    [RequirePermission("purchasing.pricebook.update")]
    public async Task<ActionResult<PriceBookMarkupSettingsDto>> UpdateMarkupSettings(
        [FromBody] UpdatePriceBookMarkupSettingsRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await markupSettings.UpdateAsync(request, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("purchasing.pricebook.update")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        if (db is null)
            return StatusCode(500, "WarehouseDbContext is not configured.");

        var sellPrices = await db.PurchaseSellPrices.ToListAsync(ct);
        var estimatePrices = await db.PurchaseItemEstimatePrices.ToListAsync(ct);
        var total = sellPrices.Count + estimatePrices.Count;

        if (total == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Sổ giá mua hàng hiện tại đang trống."));

        if (sellPrices.Count > 0)
            db.PurchaseSellPrices.RemoveRange(sellPrices);
        if (estimatePrices.Count > 0)
            db.PurchaseItemEstimatePrices.RemoveRange(estimatePrices);

        await db.SaveChangesAsync(ct);

        return Ok(new AdminClearResultDto(total, total, 0,
            $"Đã dọn sạch {total} dòng giá bán / giá dự toán trong sổ giá."));
    }
}
