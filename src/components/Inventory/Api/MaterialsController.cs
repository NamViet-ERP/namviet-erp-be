using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Api.Infrastructure.RateLimiting;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers;

public record ClearAllMaterialsResultDto(int TotalProcessed, int HardDeleted, int SoftDeleted, string Message);

[ApiController]
[Route("api/warehouse/materials")]
[Authorize]
public class MaterialsController(
    WarehouseDbContext db,
    IMaterialImportExcelService materialExcel,
    ICurrentUser? currentUser = null,
    IMaterialCodeRenameService? renameService = null,
    IMaterialSortOrderService? materialSortOrder = null) : ControllerBase
{
    private IMaterialCodeRenameService RenameService => renameService ?? new MaterialCodeRenameService(db);
    private IMaterialSortOrderService SortOrderService => materialSortOrder ?? new MaterialSortOrderService(db, currentUser);

    private sealed record FilteredMaterialsQueryResult(
        IQueryable<Material>? Query,
        List<MaterialCategory>? AllCategories,
        string? ValidationError);

    private async Task<FilteredMaterialsQueryResult> BuildFilteredMaterialsQueryAsync(
        string? search,
        string? danhMuc,
        string? nhomVatTu,
        string? loaiVatTu,
        string? phanLoai,
        string? kieu,
        int? categoryId,
        bool includeInactive,
        string? status,
        CancellationToken ct)
    {
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        if (normalizedStatus is not (null or "active" or "inactive" or "all"))
            return new FilteredMaterialsQueryResult(null, null, "Trạng thái lọc không hợp lệ. Chỉ chấp nhận: active, inactive, all.");

        var hasPathFilter = !string.IsNullOrWhiteSpace(danhMuc) || !string.IsNullOrWhiteSpace(nhomVatTu) ||
            !string.IsNullOrWhiteSpace(loaiVatTu) || !string.IsNullOrWhiteSpace(phanLoai) ||
            !string.IsNullOrWhiteSpace(kieu);

        List<MaterialCategory>? allCategories = null;
        if (hasPathFilter || categoryId.HasValue)
            allCategories = await db.MaterialCategories.AsNoTracking().ToListAsync(ct);

        var query = db.Materials.AsNoTracking().Where(m => m.DeletedAt == null);
        if (normalizedStatus is not null)
        {
            if (normalizedStatus == "active")
                query = query.Where(m => m.IsActive);
            else if (normalizedStatus == "inactive")
                query = query.Where(m => !m.IsActive);
        }
        else if (!includeInactive)
        {
            query = query.Where(m => m.IsActive);
        }

        var q = VietnameseTextSearch.Fold(search);
        if (q.Length > 0)
        {
            query = query.Where(m =>
                VietnameseTextSearch.Fold(m.MaterialName).Contains(q)
                || VietnameseTextSearch.Fold(m.MaterialCode).Contains(q));
        }

        var matchingIds = hasPathFilter
            ? MaterialCategoryHelper.CollectCategoryIdsMatchingPathFilter(
                allCategories!, danhMuc, nhomVatTu, loaiVatTu, phanLoai, kieu)
            : [];
        if (hasPathFilter)
        {
            if (matchingIds.Count == 0)
                return new FilteredMaterialsQueryResult(null, allCategories, null);
            query = query.Where(m => matchingIds.Contains(m.CategoryId));
        }

        if (categoryId.HasValue)
        {
            var subtree = MaterialCategoryHelper.CollectSelfAndDescendantIds(categoryId.Value, allCategories!);
            query = query.Where(m => subtree.Contains(m.CategoryId));
        }

        return new FilteredMaterialsQueryResult(query, allCategories, null);
    }

    [HttpGet]
    [RequireAnyPermission("wms.materials.view:all", "wms.exports.create", "wms.exports.update", "wms.imports.create", "wms.imports.update", "wms.transfers.create", "wms.export_returns.create", "wms.defects.create", "wms.stocktakes.create")]
    public async Task<ActionResult<PagedResult<MaterialDto>>> GetAll(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? danhMuc = null,
        [FromQuery] string? nhomVatTu = null,
        [FromQuery] string? loaiVatTu = null,
        [FromQuery] string? phanLoai = null,
        [FromQuery] string? kieu = null,
        [FromQuery] int? categoryId = null,
        [FromQuery] bool includeInactive = false,
        [FromQuery] bool all = false,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        var filterResult = await BuildFilteredMaterialsQueryAsync(
            search, danhMuc, nhomVatTu, loaiVatTu, phanLoai, kieu,
            categoryId, includeInactive, status, ct);
        if (filterResult.ValidationError is not null)
            return BadRequest(filterResult.ValidationError);

        (page, pageSize) = Paging.Normalize(page, pageSize);
        if (filterResult.Query is null)
            return Ok(PagedResult<MaterialDto>.Create([], 0, page, pageSize));

        var query = filterResult.Query;
        var allCategories = filterResult.AllCategories;
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);

        if (all)
        {
            var allMaterials = sortPlan.Sort(await query.ToListAsync(ct), m => m.MaterialCode);
            var catLookup = allCategories is not null
                ? allCategories.ToDictionary(c => c.Id)
                : await LoadCategoryLookupAsync(allMaterials.Select(m => m.CategoryId), ct);
            var allDtos = allMaterials.Select(m => ToDto(m, catLookup)).ToList();
            return Ok(PagedResult<MaterialDto>.Create(allDtos, allDtos.Count, 1, Math.Max(1, allDtos.Count)));
        }

        var sortedMaterials = sortPlan.Sort(await query.ToListAsync(ct), m => m.MaterialCode);
        var total = sortedMaterials.Count;
        var materials = sortedMaterials
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToList();

        var categoryById = allCategories is not null
            ? allCategories.ToDictionary(c => c.Id)
            : await LoadCategoryLookupAsync(materials.Select(m => m.CategoryId), ct);
        var items = materials.Select(m => ToDto(m, categoryById)).ToList();
        return Ok(PagedResult<MaterialDto>.Create(items, total, page, pageSize));
    }

    [HttpGet("export-excel")]
    [RequirePermission("wms.materials.view:all")]
    public async Task<IActionResult> ExportExcel(
        [FromQuery] string? search = null,
        [FromQuery] string? danhMuc = null,
        [FromQuery] string? nhomVatTu = null,
        [FromQuery] string? loaiVatTu = null,
        [FromQuery] string? phanLoai = null,
        [FromQuery] string? kieu = null,
        [FromQuery] int? categoryId = null,
        [FromQuery] bool includeInactive = false,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        var filterResult = await BuildFilteredMaterialsQueryAsync(
            search, danhMuc, nhomVatTu, loaiVatTu, phanLoai, kieu,
            categoryId, includeInactive, status, ct);
        if (filterResult.ValidationError is not null)
            return BadRequest(filterResult.ValidationError);

        List<MaterialDto> dtos;
        if (filterResult.Query is null)
        {
            dtos = [];
        }
        else
        {
            var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
            var materials = sortPlan.Sort(await filterResult.Query.ToListAsync(ct), m => m.MaterialCode);
            var categoryById = filterResult.AllCategories is not null
                ? filterResult.AllCategories.ToDictionary(c => c.Id)
                : await LoadCategoryLookupAsync(materials.Select(m => m.CategoryId), ct);
            dtos = materials.Select(m => ToDto(m, categoryById)).ToList();
        }

        var bytes = materialExcel.GenerateExportWorkbook(dtos);
        var fileName = $"danh-muc-vat-tu-{DateTime.UtcNow.AddHours(7):yyyyMMdd-HHmm}.xlsx";
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    [HttpGet("by-code")]
    [RequirePermission("wms.materials.view:all")]
    public async Task<ActionResult<MaterialDto>> GetByCodeQuery([FromQuery] string code, CancellationToken ct)
    {
        return await GetMaterialInternal(code, ct);
    }

    [HttpGet("{*code}")]
    [RequirePermission("wms.materials.view:all")]
    public async Task<ActionResult<MaterialDto>> GetById(string code, CancellationToken ct)
    {
        return await GetMaterialInternal(code, ct);
    }

    private async Task<ActionResult<MaterialDto>> GetMaterialInternal(string? code, CancellationToken ct)
    {
        var (c1, c2) = ResolveSearchCodes(code);
        if (string.IsNullOrEmpty(c1)) return NotFound();

        var m = await db.Materials.AsNoTracking()
            .FirstOrDefaultAsync(x => (x.MaterialCode == c1 || (c2 != null && x.MaterialCode == c2)) && x.DeletedAt == null, ct);
        if (m is null) return NotFound();

        var categoryById = await LoadCategoryLookupAsync([m.CategoryId], ct);
        return Ok(ToDto(m, categoryById));
    }

    [HttpPost]
    [RequirePermission("wms.materials.create")]
    public async Task<IActionResult> Create([FromBody] UpsertMaterialRequest request, CancellationToken ct)
    {
        if (await db.Materials.IgnoreQueryFilters()
                .AnyAsync(m => m.MaterialCode == request.MaterialCode && m.DeletedAt == null, ct))
            return Conflict($"Mã vật tư '{request.MaterialCode}' đã tồn tại.");
        if (!await db.MaterialCategories.AnyAsync(c => c.Id == request.CategoryId, ct))
            return BadRequest("Danh mục vật tư không tồn tại.");

        var leaf = await db.MaterialCategories.AsNoTracking().FirstAsync(c => c.Id == request.CategoryId, ct);
        if (leaf.Level < 2)
            return BadRequest("Phải chọn tối thiểu đến cấp Nhóm vật tư (cấp 2).");

        var unit = MaterialUnitHelper.NormalizeDisplayName(request.Unit);
        if (string.IsNullOrEmpty(unit))
            return BadRequest("Vui lòng chọn đơn vị tính.");
        if (!await db.MaterialUnits.AnyAsync(u => u.Name == unit && u.IsActive, ct))
            return BadRequest("Đơn vị tính không tồn tại hoặc đã ngừng dùng.");

        var origin = MaterialOriginHelper.NormalizeDisplayName(request.Origin);
        var material = new Material
        {
            MaterialCode = request.MaterialCode.Trim(),
            MaterialName = request.MaterialName.Trim(),
            CategoryId = request.CategoryId,
            Unit = unit,
            Origin = string.IsNullOrEmpty(origin) ? null : origin,
            ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim(),
            TechnicalSpec = request.TechnicalSpec,
            GeneralTechnicalSpec = request.GeneralTechnicalSpec,
            QualityStandard = request.QualityStandard,
            CeilingPrice = request.CeilingPrice is > 0 ? request.CeilingPrice : null,
            AbcClass = NormalizeAbc(request.AbcClass),
            IsConsumable = request.IsConsumable,
            IsActive = true
        };
        db.Materials.Add(material);
        await db.SaveChangesAsync(ct);

        var categoryById = await LoadCategoryLookupAsync([material.CategoryId], ct);
        return CreatedAtAction(nameof(GetById), new { code = material.MaterialCode },
            ToDto(material, categoryById));
    }

    [HttpPost("upload-image")]
    [RequireAnyPermission("wms.materials.create", "wms.materials.update")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> UploadImage(
        IFormFile file,
        [FromForm] string? materialCode,
        [FromServices] NamViet.ERP.Api.Services.Storage.IFileStorage storage,
        CancellationToken ct)
    {
        const int maxBytes = 10 * 1024 * 1024;
        if (file is null || file.Length == 0)
            return BadRequest("File ảnh không hợp lệ hoặc rỗng.");

        if (file.Length > maxBytes)
            return BadRequest("Kích thước ảnh tối đa là 10MB.");

        await using var buffer = new MemoryStream((int)Math.Min(file.Length, maxBytes));
        await using (var source = file.OpenReadStream())
            await source.CopyToAsync(buffer, ct);

        if (buffer.Length == 0)
            return BadRequest("File ảnh không hợp lệ hoặc rỗng.");
        if (buffer.Length > maxBytes)
            return BadRequest("Kích thước ảnh tối đa là 10MB.");

        var (isValid, validationError) = NamViet.ERP.Api.Services.Storage.FileUploadValidator
            .ValidateMaterialImageBytes(
                file.FileName,
                file.ContentType,
                buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        if (!isValid)
            return BadRequest(validationError);

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        var contentType = string.IsNullOrWhiteSpace(file.ContentType) ? "image/jpeg" : file.ContentType;
        var rawCode = string.IsNullOrWhiteSpace(materialCode)
            ? "mat"
            : System.Text.RegularExpressions.Regex.Replace(materialCode.Trim(), @"[^a-zA-Z0-9_-]", "_");
        if (string.IsNullOrWhiteSpace(rawCode)) rawCode = "mat";
        var relativePath = $"materials/{rawCode}_{Guid.NewGuid():N}{ext}";

        buffer.Position = 0;
        var stored = await storage.SaveAsync(buffer, relativePath, contentType, ct);

        var imageUrl = $"/api/warehouse/materials/images/{stored.StorageKey}";
        return Ok(new { imageUrl, storageKey = stored.StorageKey });
    }

    [HttpGet("images/{*key}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetImage(
        string key,
        [FromServices] NamViet.ERP.Api.Services.Storage.IFileStorage storage,
        CancellationToken ct)
    {
        if (!NamViet.ERP.Api.Services.Storage.StorageKeyPolicy.IsMaterialImage(key)) return NotFound();
        var stored = await storage.OpenReadAsync(key, ct);
        if (stored is null) return NotFound();
        return File(stored.Stream, stored.ResolveContentType(key), enableRangeProcessing: true);
    }

    [HttpGet("import-template")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    public async Task<IActionResult> DownloadImportTemplate(CancellationToken ct)
    {
        var bytes = await materialExcel.GenerateTemplateAsync(ct);
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "mau-import-danh-muc-vat-tu.xlsx");
    }

    [HttpPost("parse-import-file")]
    [RequirePermission("wms.materials.create")]
    [RequestSizeLimit(5 * 1024 * 1024 + 1024)]
    public async Task<ActionResult<MaterialImportParseResultDto>> ParseImportFile(
        IFormFile file,
        [FromQuery] string? sheetName = null,
        CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
            return BadRequest("Vui lòng chọn file import.");
        if (file.Length > 5 * 1024 * 1024)
            return BadRequest("Kích thước file vượt quá 5MB.");

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".xlsx" or ".xls" or ".csv"))
            return BadRequest("Chỉ chấp nhận file .xlsx, .xls hoặc .csv.");

        sheetName ??= Request.Form["sheetName"].ToString();
        if (string.IsNullOrWhiteSpace(sheetName)) sheetName = null;

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await materialExcel.ParseImportFileAsync(stream, file.FileName, sheetName, ct);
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
    [RequirePermission("wms.materials.create")]
    public async Task<ActionResult<MaterialImportResultDto>> ImportBatch(
        [FromBody] MaterialImportBatchRequest request, CancellationToken ct)
    {
        if (request is null || request.Rows.Count == 0)
            return BadRequest("Không có dữ liệu vật tư để import.");

        try
        {
            var result = await materialExcel.ImportBatchAsync(request, ct);
            return Ok(result);
        }
        catch (DomainRuleException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            return BadRequest($"Lỗi trong quá trình import vật tư: {ex.Message}");
        }
    }

    [HttpPut("by-code")]
    [RequirePermission("wms.materials.update")]
    public async Task<IActionResult> UpdateByCodeQuery(
        [FromQuery] string code, [FromBody] UpsertMaterialRequest request, CancellationToken ct)
    {
        return await UpdateInternal(code, request, ct);
    }

    [HttpPut("{*code}")]
    [RequirePermission("wms.materials.update")]
    public async Task<IActionResult> Update(
        string code, [FromBody] UpsertMaterialRequest request, CancellationToken ct)
    {
        return await UpdateInternal(code, request, ct);
    }

    private async Task<IActionResult> UpdateInternal(
        string? code, UpsertMaterialRequest request, CancellationToken ct)
    {
        var (c1, c2) = ResolveSearchCodes(code);
        if (string.IsNullOrEmpty(c1)) return NotFound();

        var m = await db.Materials.FirstOrDefaultAsync(
            x => (x.MaterialCode == c1 || (c2 != null && x.MaterialCode == c2)) && x.DeletedAt == null, ct);
        if (m is null) return NotFound();

        var newCode = (request.MaterialCode ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(newCode))
            return BadRequest("Mã vật tư không được để trống.");
        if (newCode.Length > 100)
            return BadRequest("Mã vật tư tối đa 100 ký tự.");

        if (!await db.MaterialCategories.AnyAsync(c => c.Id == request.CategoryId, ct))
            return BadRequest("Danh mục vật tư không tồn tại.");

        var leaf = await db.MaterialCategories.AsNoTracking().FirstAsync(c => c.Id == request.CategoryId, ct);
        if (leaf.Level < 2)
            return BadRequest("Phải chọn tối thiểu đến cấp Nhóm vật tư (cấp 2).");

        var unit = MaterialUnitHelper.NormalizeDisplayName(request.Unit);
        if (string.IsNullOrEmpty(unit))
            return BadRequest("Vui lòng chọn đơn vị tính.");
        if (!await db.MaterialUnits.AnyAsync(u => u.Name == unit && u.IsActive, ct))
            return BadRequest("Đơn vị tính không tồn tại hoặc đã ngừng dùng.");

        var origin = MaterialOriginHelper.NormalizeDisplayName(request.Origin);
        var normalizedName = request.MaterialName.Trim();
        var normalizedOrigin = string.IsNullOrEmpty(origin) ? null : origin;
        var normalizedImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? null : request.ImageUrl.Trim();
        var normalizedCeilingPrice = request.CeilingPrice is > 0 ? request.CeilingPrice : null;
        var normalizedAbc = NormalizeAbc(request.AbcClass);
        var updatedAt = DateTime.UtcNow;

        var isCodeChanged = !string.Equals(m.MaterialCode, newCode, StringComparison.Ordinal);
        if (isCodeChanged)
        {
            var oldCode = m.MaterialCode;
            var normalizedNew = newCode.ToLowerInvariant();
            var duplicateExists = await db.Materials.IgnoreQueryFilters()
                .AnyAsync(x => x.MaterialCode != oldCode && (x.MaterialCode == newCode || x.MaterialCode.ToLower() == normalizedNew), ct);
            if (duplicateExists)
                return Conflict($"Mã vật tư '{newCode}' đã tồn tại trong hệ thống.");

            var fields = new MaterialUpdateFields(
                normalizedName,
                request.CategoryId,
                unit,
                normalizedOrigin,
                normalizedImageUrl,
                request.TechnicalSpec,
                request.GeneralTechnicalSpec,
                request.QualityStandard,
                normalizedCeilingPrice,
                normalizedAbc,
                request.IsConsumable,
                updatedAt);

            try
            {
                await RenameService.RenameAndUpdateAsync(m, newCode, fields, ct);
            }
            catch (DomainRuleException ex)
            {
                return Conflict(ex.Message);
            }

            return NoContent();
        }

        m.MaterialName = normalizedName;
        m.CategoryId = request.CategoryId;
        m.Unit = unit;
        m.Origin = normalizedOrigin;
        m.ImageUrl = normalizedImageUrl;
        m.TechnicalSpec = request.TechnicalSpec;
        m.GeneralTechnicalSpec = request.GeneralTechnicalSpec;
        m.QualityStandard = request.QualityStandard;
        m.CeilingPrice = normalizedCeilingPrice;
        m.AbcClass = normalizedAbc;
        m.IsConsumable = request.IsConsumable;
        m.UpdatedAt = updatedAt;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("actions/discontinue")]
    [RequirePermission("wms.materials.update")]
    public async Task<IActionResult> DiscontinueByQuery([FromQuery] string code, CancellationToken ct)
    {
        return await DiscontinueInternal(code, ct);
    }

    [HttpPost("{code}/discontinue")]
    [RequirePermission("wms.materials.update")]
    public async Task<IActionResult> Discontinue(string code, CancellationToken ct)
    {
        return await DiscontinueInternal(code, ct);
    }

    private async Task<IActionResult> DiscontinueInternal(string? code, CancellationToken ct)
    {
        var (c1, c2) = ResolveSearchCodes(code);
        if (string.IsNullOrEmpty(c1)) return NotFound();

        var m = await db.Materials.FirstOrDefaultAsync(
            x => (x.MaterialCode == c1 || (c2 != null && x.MaterialCode == c2)) && x.DeletedAt == null, ct);
        if (m is null) return NotFound();
        if (!m.IsActive) return NoContent();

        m.IsActive = false;
        m.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("actions/reactivate")]
    [RequirePermission("wms.materials.update")]
    public async Task<IActionResult> ReactivateByQuery([FromQuery] string code, CancellationToken ct)
    {
        return await ReactivateInternal(code, ct);
    }

    [HttpPost("{code}/reactivate")]
    [RequirePermission("wms.materials.update")]
    public async Task<IActionResult> Reactivate(string code, CancellationToken ct)
    {
        return await ReactivateInternal(code, ct);
    }

    private async Task<IActionResult> ReactivateInternal(string? code, CancellationToken ct)
    {
        var (c1, c2) = ResolveSearchCodes(code);
        if (string.IsNullOrEmpty(c1)) return NotFound();

        var m = await db.Materials.FirstOrDefaultAsync(
            x => (x.MaterialCode == c1 || (c2 != null && x.MaterialCode == c2)) && x.DeletedAt == null, ct);
        if (m is null) return NotFound();
        if (m.IsActive) return NoContent();

        m.IsActive = true;
        m.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.materials.delete")]
    public async Task<ActionResult<ClearAllMaterialsResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!CheckIsAdmin())
        {
            return Forbid();
        }

        var activeMaterials = await db.Materials
            .IgnoreQueryFilters()
            .Where(m => m.DeletedAt == null)
            .ToListAsync(ct);

        if (activeMaterials.Count == 0)
        {
            return Ok(new ClearAllMaterialsResultDto(0, 0, 0, "Danh mục vật tư hiện tại đang trống."));
        }

        var usedInTx = await db.WarehouseTransactionItems
            .Where(x => x.MaterialCode != null)
            .Select(x => x.MaterialCode)
            .Distinct()
            .ToListAsync(ct);

        var usedInPo = await db.PurchaseOrderItems
            .Where(x => x.MaterialCode != null)
            .Select(x => x.MaterialCode!)
            .Distinct()
            .ToListAsync(ct);

        var usedInStocktake = await db.StocktakeItems
            .Where(x => x.MaterialCode != null)
            .Select(x => x.MaterialCode)
            .Distinct()
            .ToListAsync(ct);

        var usedInConversion = await db.ConversionItems
            .Where(x => x.MaterialCode != null)
            .Select(x => x.MaterialCode)
            .Distinct()
            .ToListAsync(ct);

        var usedInLoans = await db.ProjectMaterialLoans
            .Where(x => x.MaterialCode != null)
            .Select(x => x.MaterialCode)
            .Distinct()
            .ToListAsync(ct);

        var usedInWhInv = await db.WarehouseInventories
            .Where(x => x.Qty != 0)
            .Select(x => x.MaterialCode)
            .Distinct()
            .ToListAsync(ct);

        var usedInProjInv = await db.ProjectInventories
            .Where(x => x.ActualImportQty != 0 || x.ActualExportQty != 0 || x.PlannedImportQty != 0 || x.PlannedExportQty != 0 || x.ReservedQty != 0)
            .Select(x => x.MaterialCode)
            .Distinct()
            .ToListAsync(ct);

        var usedInRes = await db.InventoryReservations
            .Where(x => x.Status == ReservationStatus.Holding)
            .Select(x => x.MaterialCode)
            .Distinct()
            .ToListAsync(ct);

        var usedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        usedCodes.UnionWith(usedInTx);
        usedCodes.UnionWith(usedInPo);
        usedCodes.UnionWith(usedInStocktake);
        usedCodes.UnionWith(usedInConversion);
        usedCodes.UnionWith(usedInLoans);
        usedCodes.UnionWith(usedInWhInv);
        usedCodes.UnionWith(usedInProjInv);
        usedCodes.UnionWith(usedInRes);

        var unusedMaterials = new List<Material>();
        var softDeletedCount = 0;
        var now = DateTime.UtcNow;

        foreach (var m in activeMaterials)
        {
            if (usedCodes.Contains(m.MaterialCode))
            {
                m.DeletedAt = now;
                m.IsActive = false;
                m.UpdatedAt = now;
                softDeletedCount++;
            }
            else
            {
                unusedMaterials.Add(m);
            }
        }

        try
        {
            if (unusedMaterials.Count > 0)
            {
                var unusedCodes = unusedMaterials.Select(m => m.MaterialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);

                var barcodes = await db.ProductBarcodes
                    .Where(b => unusedCodes.Contains(b.MaterialCode))
                    .ToListAsync(ct);
                if (barcodes.Count > 0)
                    db.ProductBarcodes.RemoveRange(barcodes);

                var zeroWhInv = await db.WarehouseInventories
                    .Where(wi => unusedCodes.Contains(wi.MaterialCode))
                    .ToListAsync(ct);
                if (zeroWhInv.Count > 0)
                    db.WarehouseInventories.RemoveRange(zeroWhInv);

                var zeroProjInv = await db.ProjectInventories
                    .Where(pi => unusedCodes.Contains(pi.MaterialCode))
                    .ToListAsync(ct);
                if (zeroProjInv.Count > 0)
                    db.ProjectInventories.RemoveRange(zeroProjInv);

                var nonHoldingRes = await db.InventoryReservations
                    .Where(r => unusedCodes.Contains(r.MaterialCode))
                    .ToListAsync(ct);
                if (nonHoldingRes.Count > 0)
                    db.InventoryReservations.RemoveRange(nonHoldingRes);

                db.Materials.RemoveRange(unusedMaterials);
            }

            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var remaining = await db.Materials
                .IgnoreQueryFilters()
                .Where(m => m.DeletedAt == null)
                .ToListAsync(ct);
            foreach (var m in remaining)
            {
                m.DeletedAt = now;
                m.IsActive = false;
                m.UpdatedAt = now;
            }
            await db.SaveChangesAsync(ct);
            return Ok(new ClearAllMaterialsResultDto(activeMaterials.Count, 0, activeMaterials.Count,
                $"Đã lưu trữ toàn bộ {activeMaterials.Count} vật tư do có ràng buộc dữ liệu liên kết."));
        }

        var hardDeletedCount = unusedMaterials.Count;
        var totalProcessed = hardDeletedCount + softDeletedCount;
        var message = $"Đã dọn sạch {totalProcessed} vật tư ({hardDeletedCount} xóa vĩnh viễn, {softDeletedCount} lưu trữ do có dữ liệu liên kết).";

        return Ok(new ClearAllMaterialsResultDto(totalProcessed, hardDeletedCount, softDeletedCount, message));
    }

    [HttpDelete("by-code")]
    [RequirePermission("wms.materials.delete")]
    public async Task<IActionResult> DeleteByCodeQuery([FromQuery] string code, CancellationToken ct)
    {
        return await DeleteInternal(code, ct);
    }

    [HttpDelete("{*code}")]
    [RequirePermission("wms.materials.delete")]
    public async Task<IActionResult> Delete(string code, CancellationToken ct)
    {
        return await DeleteInternal(code, ct);
    }

    private bool CheckIsAdmin() => AdminRoleCheck.IsAdmin(currentUser, User);

    private async Task<IActionResult> DeleteInternal(string? code, CancellationToken ct)
    {
        var (c1, c2) = ResolveSearchCodes(code);
        if (string.IsNullOrEmpty(c1)) return NotFound();

        var m = await db.Materials.FirstOrDefaultAsync(
            x => (x.MaterialCode == c1 || (c2 != null && x.MaterialCode == c2)) && x.DeletedAt == null, ct);
        if (m is null) return NotFound();

        if (await MaterialUsageHelper.IsInUseAsync(db, m.MaterialCode, ct))
        {
            return Conflict(new
            {
                message = "Vật tư đang được dùng trong dự án, kho hoặc phiếu. Hãy dùng «Ngừng sử dụng» để giữ lịch sử.",
                canDiscontinue = true
            });
        }

        m.DeletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("actions/cleanup-false-specs")]
    [RequirePermission("wms.materials.update")]
    public async Task<IActionResult> CleanupFalseEquipmentSpecs(CancellationToken ct)
    {
        var materials = await db.Materials
            .Where(m => m.GeneralTechnicalSpec != null &&
                        (m.GeneralTechnicalSpec.Contains("kW") || m.GeneralTechnicalSpec.Contains("Pa") || m.GeneralTechnicalSpec.Contains("m³/h")) &&
                        (m.MaterialCode.StartsWith("BÔ-") || m.MaterialCode.StartsWith("BH-") || m.MaterialCode.StartsWith("TH-") ||
                         m.MaterialCode.StartsWith("IN-") || m.MaterialCode.StartsWith("ONG-") || m.MaterialCode.StartsWith("PK-") ||
                         m.MaterialCode.StartsWith("LB-") || m.MaterialCode.StartsWith("VT-")))
            .ToListAsync(ct);

        var cleanedCount = 0;
        foreach (var m in materials)
        {
            var genSpec = m.GeneralTechnicalSpec ?? string.Empty;
            if (genSpec.Contains("Động cơ", StringComparison.OrdinalIgnoreCase) ||
                genSpec.Contains("Quạt", StringComparison.OrdinalIgnoreCase) ||
                genSpec.Contains("Bơm", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            m.GeneralTechnicalSpec = null;
            m.UpdatedAt = DateTime.UtcNow;
            cleanedCount++;
        }

        if (cleanedCount > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return Ok(new { cleanedCount, message = $"Đã làm sạch thông số thiết bị sai lệch cho {cleanedCount} vật tư." });
    }

    private async Task<IReadOnlyDictionary<int, MaterialCategory>> LoadCategoryLookupAsync(
        IEnumerable<int> leafCategoryIds,
        CancellationToken ct)
    {
        var lookup = new Dictionary<int, MaterialCategory>();
        var pending = leafCategoryIds.Distinct().ToHashSet();

        while (pending.Count > 0)
        {
            var batch = pending.ToList();
            pending.Clear();

            var rows = await db.MaterialCategories.AsNoTracking()
                .Where(c => batch.Contains(c.Id))
                .ToListAsync(ct);

            foreach (var category in rows)
            {
                lookup[category.Id] = category;
                if (category.ParentId is int parentId && !lookup.ContainsKey(parentId))
                    pending.Add(parentId);
            }
        }

        return lookup;
    }

    private static (string Primary, string? Secondary) ResolveSearchCodes(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return (string.Empty, null);
        var trimmed = code.Trim();
        if (trimmed.Contains('%'))
        {
            try
            {
                var unescaped = Uri.UnescapeDataString(trimmed);
                if (!string.Equals(unescaped, trimmed, StringComparison.Ordinal))
                    return (trimmed, unescaped);
            }
            catch
            {
                // Ignore invalid hex in URI sequence
            }
        }
        return (trimmed, null);
    }

    private static string? NormalizeAbc(string? value)
    {
        var v = value?.Trim().ToUpperInvariant();
        return v is "A" or "B" or "C" ? v : null;
    }

    private MaterialDto ToDto(Material m, IReadOnlyDictionary<int, MaterialCategory> categoryById)
    {
        categoryById.TryGetValue(m.CategoryId, out var leaf);
        var path = MaterialCategoryHelper.BuildPath(leaf, categoryById);
        var hidePrices = currentUser != null && !PriceVisibility.CanViewPrices(currentUser);
        return new MaterialDto(
            m.MaterialCode, m.MaterialName, m.CategoryId, leaf?.Name,
            path,
            m.Unit, m.TechnicalSpec, m.GeneralTechnicalSpec, m.QualityStandard,
            hidePrices ? null : m.CeilingPrice, m.AbcClass,
            m.IsConsumable, m.IsActive,
            m.Origin, m.ImageUrl);
    }
}
