using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Purchasing;

public record ServiceExpenseItemDto(
    int Id,
    string Code,
    string Name,
    string Type,
    string Unit,
    decimal? ReferencePrice,
    string? Description,
    bool IsActive,
    int SortOrder,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public record CreateServiceExpenseItemRequest(
    string Code,
    string Name,
    string Type,
    string Unit,
    decimal? ReferencePrice,
    string? Description,
    bool IsActive = true,
    int SortOrder = 0);

public record UpdateServiceExpenseItemRequest(
    string Code,
    string Name,
    string Type,
    string Unit,
    decimal? ReferencePrice,
    string? Description,
    bool IsActive,
    int SortOrder);

public record ServiceExpenseItemPagedResponse(
    IReadOnlyList<ServiceExpenseItemDto> Items,
    int Total,
    int Page,
    int PageSize,
    int TotalPages);

[ApiController]
[Route("api/purchasing/service-items")]
[Authorize]
public class ServiceExpenseItemsController(
    WarehouseDbContext db,
    IServiceExpenseImportExcelService? excelService = null,
    ICurrentUser? currentUser = null) : ControllerBase
{
    private IServiceExpenseImportExcelService ExcelService => excelService ?? new ServiceExpenseImportExcelService(db);

    private IQueryable<ServiceExpenseItem> BuildFilteredQuery(string? search, string? type, bool? isActive)
    {
        var query = db.ServiceExpenseItems
            .AsNoTracking()
            .Where(s => s.DeletedAt == null);

        var q = VietnameseTextSearch.Fold(search);
        if (q.Length > 0)
        {
            query = query.Where(s =>
                VietnameseTextSearch.Fold(s.Code).Contains(q)
                || VietnameseTextSearch.Fold(s.Name).Contains(q)
                || VietnameseTextSearch.Fold(s.Description).Contains(q));
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            var normType = type.Trim().ToLowerInvariant();
            query = query.Where(s => s.Type == normType);
        }

        if (isActive.HasValue)
        {
            query = query.Where(s => s.IsActive == isActive.Value);
        }

        return query;
    }

    [HttpGet]
    [RequireAnyPermission("wms.services.view:all", "wms.projects.view:all", "wms.materials.view:all", "purchasing.plans.view")]
    public async Task<ActionResult<ServiceExpenseItemPagedResponse>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] string? type = null,
        [FromQuery] bool? isActive = null,
        [FromQuery] bool all = false,
        CancellationToken ct = default)
    {
        var query = BuildFilteredQuery(search, type, isActive)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Code);

        var total = await query.CountAsync(ct);

        List<ServiceExpenseItem> entities;
        if (all)
        {
            entities = await query.ToListAsync(ct);
            page = 1;
            pageSize = total > 0 ? total : 1;
        }
        else
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 200);
            entities = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);
        }

        var dtos = entities.Select(s => new ServiceExpenseItemDto(
            s.Id,
            s.Code,
            s.Name,
            s.Type,
            s.Unit,
            s.ReferencePrice,
            s.Description,
            s.IsActive,
            s.SortOrder,
            s.CreatedAt,
            s.UpdatedAt)).ToList();

        var totalPages = pageSize > 0 ? (int)Math.Ceiling((double)total / pageSize) : 0;

        return Ok(new ServiceExpenseItemPagedResponse(dtos, total, page, pageSize, totalPages));
    }

    [HttpGet("{id:int}")]
    [RequireAnyPermission("wms.services.view:all", "wms.projects.view:all", "wms.materials.view:all", "purchasing.plans.view")]
    public async Task<ActionResult<ServiceExpenseItemDto>> GetById(int id, CancellationToken ct)
    {
        var item = await db.ServiceExpenseItems
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAt == null, ct);

        if (item is null) return NotFound("Không tìm thấy dịch vụ/chi phí.");

        return Ok(new ServiceExpenseItemDto(
            item.Id,
            item.Code,
            item.Name,
            item.Type,
            item.Unit,
            item.ReferencePrice,
            item.Description,
            item.IsActive,
            item.SortOrder,
            item.CreatedAt,
            item.UpdatedAt));
    }

    [HttpPost]
    [RequireAnyPermission("wms.services.create", "wms.materials.create", "wms.projects.update", "purchasing.plans.create")]
    public async Task<ActionResult<ServiceExpenseItemDto>> Create(
        [FromBody] CreateServiceExpenseItemRequest request,
        CancellationToken ct)
    {
        var code = request.Code?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
            return BadRequest("Mã dịch vụ / chi phí là bắt buộc.");

        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest("Tên dịch vụ / chi phí là bắt buộc.");

        var type = request.Type?.Trim().ToLowerInvariant();
        if (type != "service" && type != "expense")
            type = "service";

        var unit = request.Unit?.Trim();
        if (string.IsNullOrWhiteSpace(unit))
            return BadRequest("Đơn vị tính là bắt buộc.");

        var exists = await db.ServiceExpenseItems
            .AnyAsync(s => s.Code == code && s.DeletedAt == null, ct);
        if (exists)
            return Conflict($"Mã '{code}' đã tồn tại trong danh mục dịch vụ & chi phí.");

        var now = DateTime.UtcNow;
        var entity = new ServiceExpenseItem
        {
            Code = code,
            Name = name,
            Type = type,
            Unit = unit,
            ReferencePrice = request.ReferencePrice >= 0 ? request.ReferencePrice : null,
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            IsActive = request.IsActive,
            SortOrder = request.SortOrder,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.ServiceExpenseItems.Add(entity);
        await db.SaveChangesAsync(ct);

        var dto = new ServiceExpenseItemDto(
            entity.Id,
            entity.Code,
            entity.Name,
            entity.Type,
            entity.Unit,
            entity.ReferencePrice,
            entity.Description,
            entity.IsActive,
            entity.SortOrder,
            entity.CreatedAt,
            entity.UpdatedAt);

        return CreatedAtAction(nameof(GetById), new { id = entity.Id }, dto);
    }

    [HttpPut("{id:int}")]
    [RequireAnyPermission("wms.services.update", "wms.materials.update", "wms.projects.update", "purchasing.plans.update")]
    public async Task<ActionResult<ServiceExpenseItemDto>> Update(
        int id,
        [FromBody] UpdateServiceExpenseItemRequest request,
        CancellationToken ct)
    {
        var entity = await db.ServiceExpenseItems
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAt == null, ct);

        if (entity is null) return NotFound("Không tìm thấy dịch vụ/chi phí.");

        var code = request.Code?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
            return BadRequest("Mã dịch vụ / chi phí là bắt buộc.");

        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest("Tên dịch vụ / chi phí là bắt buộc.");

        var type = request.Type?.Trim().ToLowerInvariant();
        if (type != "service" && type != "expense")
            type = "service";

        var unit = request.Unit?.Trim();
        if (string.IsNullOrWhiteSpace(unit))
            return BadRequest("Đơn vị tính là bắt buộc.");

        var exists = await db.ServiceExpenseItems
            .AnyAsync(s => s.Id != id && s.Code == code && s.DeletedAt == null, ct);
        if (exists)
            return Conflict($"Mã '{code}' đã được sử dụng bởi dịch vụ/chi phí khác.");

        entity.Code = code;
        entity.Name = name;
        entity.Type = type;
        entity.Unit = unit;
        entity.ReferencePrice = request.ReferencePrice >= 0 ? request.ReferencePrice : null;
        entity.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        entity.IsActive = request.IsActive;
        entity.SortOrder = request.SortOrder;
        entity.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return Ok(new ServiceExpenseItemDto(
            entity.Id,
            entity.Code,
            entity.Name,
            entity.Type,
            entity.Unit,
            entity.ReferencePrice,
            entity.Description,
            entity.IsActive,
            entity.SortOrder,
            entity.CreatedAt,
            entity.UpdatedAt));
    }

    [HttpPatch("{id:int}/toggle-active")]
    [RequireAnyPermission("wms.services.update", "wms.materials.update", "wms.projects.update", "purchasing.plans.update")]
    public async Task<ActionResult<ServiceExpenseItemDto>> ToggleActive(int id, CancellationToken ct)
    {
        var entity = await db.ServiceExpenseItems
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAt == null, ct);

        if (entity is null) return NotFound("Không tìm thấy dịch vụ/chi phí.");

        entity.IsActive = !entity.IsActive;
        entity.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Ok(new ServiceExpenseItemDto(
            entity.Id,
            entity.Code,
            entity.Name,
            entity.Type,
            entity.Unit,
            entity.ReferencePrice,
            entity.Description,
            entity.IsActive,
            entity.SortOrder,
            entity.CreatedAt,
            entity.UpdatedAt));
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequireAnyPermission("wms.services.delete", "wms.materials.delete", "wms.projects.update", "purchasing.plans.update")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        var items = await db.ServiceExpenseItems
            .IgnoreQueryFilters()
            .Where(s => s.DeletedAt == null)
            .ToListAsync(ct);

        if (items.Count == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Danh mục dịch vụ/chi phí hiện tại đang trống."));

        var usedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        usedCodes.UnionWith(await db.PurchasePlanLines.Where(l => l.MaterialCode != null).Select(l => l.MaterialCode!).Distinct().ToListAsync(ct));
        usedCodes.UnionWith(await db.PurchaseOrderItems.Where(i => i.MaterialCode != null).Select(i => i.MaterialCode!).Distinct().ToListAsync(ct));
        usedCodes.UnionWith(await db.PurchaseEstimateLines.Where(l => l.MaterialCode != null).Select(l => l.MaterialCode!).Distinct().ToListAsync(ct));

        var unused = new List<ServiceExpenseItem>();
        var archivedCount = 0;
        var now = DateTime.UtcNow;

        foreach (var item in items)
        {
            if (usedCodes.Contains(item.Code))
            {
                item.IsActive = false;
                item.UpdatedAt = now;
                archivedCount++;
            }
            else
            {
                unused.Add(item);
            }
        }

        if (unused.Count > 0)
            db.ServiceExpenseItems.RemoveRange(unused);

        await db.SaveChangesAsync(ct);

        var hardDeleted = unused.Count;
        var total = hardDeleted + archivedCount;
        return Ok(new AdminClearResultDto(total, hardDeleted, archivedCount,
            $"Đã dọn sạch {total} dịch vụ/chi phí ({hardDeleted} xóa vĩnh viễn, {archivedCount} ngừng kích hoạt do có dữ liệu liên kết)."));
    }

    [HttpDelete("{id:int}")]
    [RequireAnyPermission("wms.services.delete", "wms.materials.delete", "wms.projects.update", "purchasing.plans.update")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var entity = await db.ServiceExpenseItems
            .FirstOrDefaultAsync(s => s.Id == id && s.DeletedAt == null, ct);

        if (entity is null) return NotFound("Không tìm thấy dịch vụ/chi phí.");

        var isReferenced = await db.PurchasePlanLines
            .AnyAsync(l => l.MaterialCode == entity.Code, ct);

        if (isReferenced)
        {
            return Conflict(
                $"Mã '{entity.Code}' đang được sử dụng trong Kế hoạch mua hàng, không thể xóa. Bạn có thể tắt kích hoạt thay vì xóa.");
        }

        entity.DeletedAt = DateTime.UtcNow;
        entity.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return NoContent();
    }

    [HttpGet("export-excel")]
    [RequireAnyPermission("wms.services.view:all", "wms.projects.view:all", "wms.materials.view:all", "purchasing.plans.view")]
    public async Task<IActionResult> ExportExcel(
        [FromQuery] string? search = null,
        [FromQuery] string? type = null,
        [FromQuery] bool? isActive = null,
        CancellationToken ct = default)
    {
        var entities = await BuildFilteredQuery(search, type, isActive)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Code)
            .ToListAsync(ct);

        var bytes = ExcelService.GenerateExportWorkbook(entities);
        var fileName = $"danh-muc-dich-vu-chi-phi-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx";
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    [HttpGet("import-template")]
    [RequireAnyPermission("wms.services.view:all", "wms.projects.view:all", "wms.materials.view:all", "purchasing.plans.view")]
    public async Task<IActionResult> DownloadImportTemplate(CancellationToken ct)
    {
        var bytes = await ExcelService.GenerateTemplateAsync(ct);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "mau-import-dich-vu-chi-phi.xlsx");
    }

    [HttpPost("parse-import-file")]
    [RequireAnyPermission("wms.services.create", "wms.materials.create", "wms.projects.update", "purchasing.plans.create")]
    [RequestSizeLimit(5 * 1024 * 1024 + 1024)]
    public async Task<ActionResult<ServiceExpenseImportParseResultDto>> ParseImportFile(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest("Vui lòng chọn file import.");
        if (file.Length > 5 * 1024 * 1024)
            return BadRequest("Kích thước file vượt quá 5MB.");

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".xlsx" or ".xls" or ".csv"))
            return BadRequest("Chỉ chấp nhận file .xlsx, .xls hoặc .csv.");

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await ExcelService.ParseImportFileAsync(stream, file.FileName, ct);
            return Ok(result);
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            return BadRequest($"Không thể đọc dữ liệu file: {ex.Message}");
        }
    }

    [HttpPost("import-batch")]
    [RequireAnyPermission("wms.services.create", "wms.materials.create", "wms.projects.update", "purchasing.plans.create")]
    public async Task<ActionResult<ServiceExpenseImportResultDto>> ImportBatch(
        [FromBody] ServiceExpenseImportBatchRequest request,
        CancellationToken ct)
    {
        if (request is null || request.Rows.Count == 0)
            return BadRequest("Không có dữ liệu dịch vụ/chi phí để import.");

        try
        {
            var result = await ExcelService.ImportBatchAsync(request, ct);
            return Ok(result);
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            return BadRequest($"Lỗi trong quá trình import: {ex.Message}");
        }
    }
}
