using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/suppliers/price-book")]
[Authorize]
public class SupplierPriceBookController(
    ISupplierPriceBookService service,
    WarehouseDbContext? db = null,
    ICurrentUser? currentUser = null) : ControllerBase
{
    [HttpGet]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<SupplierPriceBookListResponseDto>> List(
        [FromQuery] int? supplierId,
        [FromQuery] int? categoryId,
        [FromQuery] string? search,
        [FromQuery] string? status,
        [FromQuery] bool includeHistory = false,
        CancellationToken ct = default) =>
        Ok(await service.ListAsync(supplierId, categoryId, search, status, includeHistory, ct));

    [HttpGet("history")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<IReadOnlyList<SupplierPriceEntryDto>>> History(
        [FromQuery] int? supplierId,
        [FromQuery] string materialCode,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.HistoryAsync(supplierId, materialCode, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("suggest")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<IReadOnlyList<SupplierPriceEntryDto>>> Suggest(
        [FromQuery] string materialCode,
        [FromQuery] int? supplierId,
        [FromQuery] DateOnly? asOfDate,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.SuggestAsync(materialCode, supplierId, asOfDate, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("latest-purchase")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<LatestPurchaseSuggestionDto>> LatestPurchase(
        [FromQuery] string materialCode,
        [FromQuery] int? supplierId,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.GetLatestPurchaseAsync(materialCode, supplierId, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Create(
        [FromBody] CreateSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.CreateAsync(request, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPut("{id:guid}")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Update(
        Guid id,
        [FromBody] UpdateSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.UpdateAsync(id, request, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPost("{id:guid}/deactivate")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Deactivate(Guid id, CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.DeactivateAsync(id, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPost("{id:guid}/approve")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Approve(Guid id, CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.ApproveAsync(id, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPost("{id:guid}/reject")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceEntryDto>> Reject(
        Guid id,
        [FromBody] RejectSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.RejectAsync(id, request, ct));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (PurchasingConflictException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        try
        {
            await service.DeleteAsync(id, ct);
            return NoContent();
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("export")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<IActionResult> Export(
        [FromQuery] int? supplierId,
        [FromQuery] int? categoryId,
        [FromQuery] string? search,
        [FromQuery] string? status,
        [FromQuery] bool includeHistory = false,
        CancellationToken ct = default)
    {
        var bytes = await service.ExportExcelAsync(supplierId, categoryId, search, status, includeHistory, ct);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Bao_Cao_So_Gia_NCC.xlsx");
    }

    [HttpGet("settings")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public async Task<ActionResult<SupplierPriceBookSettingsDto>> GetSettings(CancellationToken ct = default) =>
        Ok(await service.GetSettingsAsync(ct));

    [HttpPut("settings")]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<SupplierPriceBookSettingsDto>> UpdateSettings(
        [FromBody] UpdateSupplierPriceBookSettingsRequest request,
        CancellationToken ct = default)
    {
        try
        {
            return Ok(await service.UpdateSettingsAsync(request, ct));
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("import-template")]
    [RequirePermission("purchasing.supplier_price_book.view")]
    public IActionResult DownloadImportTemplate() =>
        File(
            service.BuildImportTemplate(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Mau_Bang_Gia_NCC.xlsx");

    [HttpPost("import-preview")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    [Consumes("multipart/form-data")]
    public async Task<ActionResult<SupplierPriceImportPreviewResponseDto>> ImportPreview(
        IFormFile? file,
        CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "Vui lòng chọn file Excel (.xlsx)." });

        await using var stream = file.OpenReadStream();
        return Ok(await service.PreviewImportAsync(stream, ct));
    }

    [HttpPost("import-commit")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    public async Task<ActionResult<SupplierPriceImportCommitResultDto>> ImportCommit(
        [FromBody] SupplierPriceImportCommitRequest request,
        CancellationToken ct = default) =>
        Ok(await service.CommitImportAsync(request, ct));

    [HttpPost("upload-image")]
    [RequirePermission("purchasing.supplier_price_book.create")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> UploadImage(
        IFormFile? file,
        [FromForm] string? materialCode,
        [FromServices] IFileStorage storage,
        CancellationToken ct = default)
    {
        const int maxBytes = 10 * 1024 * 1024;
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "File ảnh không hợp lệ hoặc rỗng." });

        if (file.Length > maxBytes)
            return BadRequest(new { message = "Kích thước ảnh tối đa là 10MB." });

        await using var buffer = new MemoryStream((int)Math.Min(file.Length, maxBytes));
        await using (var source = file.OpenReadStream())
            await source.CopyToAsync(buffer, ct);

        if (buffer.Length == 0)
            return BadRequest(new { message = "File ảnh không hợp lệ hoặc rỗng." });
        if (buffer.Length > maxBytes)
            return BadRequest(new { message = "Kích thước ảnh tối đa là 10MB." });

        var (isValid, validationError) = FileUploadValidator.ValidateMaterialImageBytes(
            file.FileName,
            file.ContentType,
            buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        if (!isValid)
            return BadRequest(new { message = validationError });

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        var contentType = string.IsNullOrWhiteSpace(file.ContentType) ? "image/jpeg" : file.ContentType;
        var rawCode = string.IsNullOrWhiteSpace(materialCode)
            ? "spb"
            : System.Text.RegularExpressions.Regex.Replace(materialCode.Trim(), @"[^a-zA-Z0-9_-]", "_");
        if (string.IsNullOrWhiteSpace(rawCode)) rawCode = "spb";
        var relativePath = $"supplier-prices/{rawCode}_{Guid.NewGuid():N}{ext}";

        buffer.Position = 0;
        var stored = await storage.SaveAsync(buffer, relativePath, contentType, ct);

        var imageUrl = $"/api/suppliers/price-book/images/{stored.StorageKey}";
        return Ok(new { imageUrl, storageKey = stored.StorageKey });
    }

    [HttpGet("images/{*key}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetImage(
        string key,
        [FromServices] IFileStorage storage,
        CancellationToken ct = default)
    {
        if (!StorageKeyPolicy.IsSupplierPriceImage(key))
            return NotFound();

        var stored = await storage.OpenReadAsync(key, ct);
        if (stored is null)
            return NotFound();

        return File(stored.Stream, stored.ResolveContentType(key), enableRangeProcessing: true);
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("purchasing.supplier_price_book.approve")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        if (db is null)
            return StatusCode(500, "WarehouseDbContext is not configured.");

        var entries = await db.SupplierPriceEntries.ToListAsync(ct);
        var total = entries.Count;

        if (total == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Bảng giá nhà cung cấp hiện tại đang trống."));

        db.SupplierPriceEntries.RemoveRange(entries);
        await db.SaveChangesAsync(ct);

        return Ok(new AdminClearResultDto(total, total, 0,
            $"Đã dọn sạch {total} dòng giá nhà cung cấp."));
    }
}
